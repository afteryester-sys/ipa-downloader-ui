using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using IPAStudio.Core.Diagnostics;
using IPAStudio.Core.Localization;
using IPAStudio.Core.Models;
using IPAStudio.Core.Tools;

namespace IPAStudio.Core.Services;

/// <summary>Which part of the download is currently happening.</summary>
public enum DownloadPhase
{
    /// <summary>
    /// ipatool has started but no bytes have moved yet: keychain unlock, Apple
    /// authentication handshake (and anisette provisioning on v3). On a slow link
    /// this can legitimately take 5-20 s, so the UI must show it as live activity
    /// rather than a frozen "preparing" label.
    /// </summary>
    Connecting,

    /// <summary>Bytes are actively moving.</summary>
    Transferring,

    /// <summary>
    /// Transfer finished; ipatool is repackaging the archive (sinf / iTunesMetadata
    /// injection). No byte movement, but the tool is busy.
    /// </summary>
    Finalizing,
}

/// <summary>Progress snapshot reported while downloading an IPA.</summary>
public readonly record struct DownloadProgress(
    double Percent,
    long DownloadedBytes,
    long TotalBytes,
    double SpeedBps,
    DownloadPhase Phase = DownloadPhase.Transferring,
    TimeSpan Elapsed = default,
    int Attempt = 1)
{
    /// <summary>True while ipatool is repackaging after the transfer.</summary>
    public bool Finalizing => Phase == DownloadPhase.Finalizing;

    /// <summary>True while authenticating / before the first byte arrives.</summary>
    public bool Connecting => Phase == DownloadPhase.Connecting;
}

/// <summary>Result of a completed download.</summary>
public sealed class DownloadResult
{
    public bool Success { get; init; }

    public string? IpaPath { get; init; }

    /// <summary>Localized, user-facing failure message. Safe to show verbatim.</summary>
    public string? Error { get; init; }

    /// <summary>Raw tool output behind <see cref="Error"/>. For the log, never for the UI.</summary>
    public string? Detail { get; init; }

    /// <summary>True when the ipatool session is no longer valid and the user must sign in again.</summary>
    public bool SessionExpired { get; init; }

    /// <summary>True when the failure was "the Apple ID does not own this app".</summary>
    public bool LicenseRequired { get; init; }

    /// <summary>
    /// Numeric App Store ID resolved automatically during download when the caller supplied
    /// <see cref="AppEntry.AppStoreId"/> &lt;= 0. Callers can persist ownership or retry
    /// explicit licensing against this ID instead of <c>0</c>.
    /// </summary>
    public long? ResolvedAppStoreId { get; init; }

    public DownloadResult WithResolvedAppStoreId(long? resolvedId) =>
        resolvedId is > 0 && ResolvedAppStoreId is null
            ? new DownloadResult
            {
                Success = Success,
                IpaPath = IpaPath,
                Error = Error,
                Detail = Detail,
                SessionExpired = SessionExpired,
                LicenseRequired = LicenseRequired,
                ResolvedAppStoreId = resolvedId,
            }
            : this;

    public static DownloadResult Ok(string path) => new() { Success = true, IpaPath = path };

    public static DownloadResult Fail(string error, string? detail = null) =>
        new() { Error = error, Detail = detail };

    public static DownloadResult Expired(string detail) =>
        new() { Error = Loc.Get("L.Error.SessionExpired"), Detail = detail, SessionExpired = true };

    public static DownloadResult NeedsLicense(string detail) =>
        new() { Error = Loc.Get("L.Error.NotPurchased"), Detail = detail, LicenseRequired = true };
}

/// <summary>Result of fetching purchase history for the signed-in Apple ID.</summary>
public sealed class PurchasesResult
{
    public bool Success { get; init; }
    public IReadOnlyList<PurchasedApp> Apps { get; init; } = Array.Empty<PurchasedApp>();
    public string? Error { get; init; }
    public string? Detail { get; init; }
    public bool SessionExpired { get; init; }

    public static PurchasesResult Ok(IReadOnlyList<PurchasedApp> apps) =>
        new() { Success = true, Apps = apps };

    public static PurchasesResult Fail(string error, string? detail = null) =>
        new() { Error = error, Detail = detail };

    public static PurchasesResult Expired(string detail) =>
        new() { Error = Loc.Get("L.Error.SessionExpired"), Detail = detail, SessionExpired = true };
}

/// <summary>Result of listing external version identifiers for an app.</summary>
public sealed class ListVersionsResult
{
    public bool Success { get; init; }
    public IReadOnlyList<string> Versions { get; init; } = Array.Empty<string>();
    public string? Error { get; init; }
    public string? Detail { get; init; }
    public bool SessionExpired { get; init; }

    public static ListVersionsResult Ok(IReadOnlyList<string> versions) =>
        new() { Success = true, Versions = versions };

    public static ListVersionsResult Fail(string error, string? detail = null) =>
        new() { Error = error, Detail = detail };

    public static ListVersionsResult Expired(string detail) =>
        new() { Error = Loc.Get("L.Error.SessionExpired"), Detail = detail, SessionExpired = true };
}

/// <summary>What to do when the target .ipa already exists on disk.</summary>
public enum FileConflictDecision
{
    /// <summary>Overwrite the existing file (only after the new one downloads).</summary>
    Replace,

    /// <summary>Keep the old file and save the new one under a numbered name.</summary>
    KeepBoth,

    /// <summary>Skip this download entirely and leave the old file untouched.</summary>
    Cancel,
}

/// <summary>Details shown to the user when a download would overwrite an existing file.</summary>
public sealed record FileConflictRequest(
    string AppName,
    string ExistingPath,
    long ExistingSizeBytes,
    DateTime ExistingModifiedLocal);

/// <summary>
/// The user's answer. <paramref name="ApplyToAll"/> reuses this decision for every
/// later conflict in the same queue run, so a large batch is not interrupted once per
/// item.
/// </summary>
public sealed record FileConflictResponse(FileConflictDecision Decision, bool ApplyToAll);

/// <summary>
/// App Store operations via ipatool:
///   search, purchase (obtain license), download (with progress), list-versions.
/// </summary>
public sealed partial class DownloadService
{
    private readonly ToolLocator _tools;
    private readonly ProcessRunner _runner;
    private readonly HttpClient _http;
    private readonly AuthService _auth;

    // ---- Progress-bar parsing (ipatool v2 and v3 both render a CR progress bar) ----

    [GeneratedRegex(@"PROGRESS:\s*(\d{1,3}(?:[.,]\d+)?)|(\d{1,3}(?:[.,]\d+)?)\s*%")]
    private static partial Regex PercentRegex();

    /// <summary>Matches "12.3/45.6 MB" and "12.3 MB/45.6 MB" inside the progress bar.</summary>
    [GeneratedRegex(@"([\d]+(?:[.,]\d+)?)\s*([KkMmGg]i?B|B)?\s*/\s*([\d]+(?:[.,]\d+)?)\s*([KkMmGg]i?B|B)")]
    private static partial Regex BytesPairRegex();

    /// <summary>
    /// Matches a lone size such as "149.5 MB" — the form the bar falls back to when the
    /// total is unknown and it renders as a spinner instead of a percentage. The negative
    /// lookahead for "/" keeps it off both the left half of a "149.5/172 MB" pair and the
    /// "18.3 MB/s" speed, either of which would otherwise be read as bytes transferred.
    /// </summary>
    [GeneratedRegex(@"([\d]+(?:[.,]\d+)?)\s*([KkMmGg]i?B)\b(?!\s*/)")]
    private static partial Regex SingleBytesRegex();

    /// <summary>Matches "1.23 MB/s".</summary>
    [GeneratedRegex(@"([\d]+(?:[.,]\d+)?)\s*([KkMmGg]i?B|B)\s*/\s*s\b")]
    private static partial Regex SpeedRegex();

    [GeneratedRegex(@"license.*required|not.*purchased|purchase.*required|9610", RegexOptions.IgnoreCase)]
    private static partial Regex LicenseRequiredRegex();

    [GeneratedRegex(@"\balready\s+(?:purchased|own(?:ed)?|licensed|bought|have|acquired|in\s+(?:your\s+)?(?:library|account|purchases))\b", RegexOptions.IgnoreCase)]
    private static partial Regex AlreadyOwnedRegex();

    /// <summary>
    /// Network-level failures that are worth retrying. Deliberately excludes auth and
    /// license errors — retrying those just burns another Apple handshake.
    /// </summary>
    [GeneratedRegex(@"timeout|timed out|deadline exceeded|connection reset|connection refused|reset by peer|broken pipe|unexpected EOF|\bEOF\b|i/o timeout|no such host|temporary failure|network is unreachable|TLS handshake|\b50[234]\b|failed to open output IPA|minizip:.*failed|sharing violation|being used by another process",
        RegexOptions.IgnoreCase)]
    private static partial Regex TransientRegex();

    /// <summary>Windows absolute path ending in .ipa, used to recover the real output path.</summary>
    [GeneratedRegex(@"([A-Za-z]:\\[^\r\n""']+\.ipa)")]
    private static partial Regex IpaPathRegex();

    /// <summary>Log marker written when the ipatool session has expired. Consumers key on
    /// <see cref="DownloadResult.SessionExpired"/> (not on message text) to send the user
    /// back to the login screen, so the wording can be localized freely.</summary>
    public const string SessionExpiredDetail =
        "SESSION_EXPIRED: account file is not protected. Please sign in again.";

    /// <summary>
    /// Total attempts for a single download. Retries only happen for transient network
    /// failures and stalls, never for auth/license errors.
    /// </summary>
    public int MaxAttempts { get; set; } = 3;

    /// <summary>
    /// Kill-and-retry threshold once bytes have started moving. On a bad connection
    /// ipatool can sit on a dead socket indefinitely; restarting is far faster than
    /// waiting for the OS TCP timeout.
    /// </summary>
    public TimeSpan StallTimeout { get; set; } = TimeSpan.FromSeconds(75);

    /// <summary>Kill-and-retry threshold while still authenticating (no bytes yet).</summary>
    public TimeSpan ConnectTimeout { get; set; } = TimeSpan.FromSeconds(120);

    /// <summary>How often the UI receives a progress snapshot.</summary>
    private static readonly TimeSpan ReportInterval = TimeSpan.FromMilliseconds(250);

    /// <summary>
    /// Asks the user what to do when the target file already exists. Set once by the UI
    /// layer at startup (Core must not reference WPF), mirroring how the 2FA prompt is
    /// supplied to <see cref="AuthService"/>.
    ///
    /// When left null nothing prompts, and downloads fall back to
    /// <see cref="FileConflictDecision.KeepBoth"/> — the choice that cannot destroy a
    /// file the user already has.
    /// </summary>
    public Func<FileConflictRequest, CancellationToken, Task<FileConflictResponse>>? FileConflictResolver { get; set; }

    /// <summary>"Apply to all" answer, valid until <see cref="ResetFileConflictScope"/>.</summary>
    private FileConflictDecision? _stickyConflictDecision;

    /// <summary>
    /// Forgets a previous "apply to all" answer. Called when a queue run starts so the
    /// choice never silently leaks into an unrelated batch later in the session.
    /// </summary>
    public void ResetFileConflictScope() => _stickyConflictDecision = null;

    /// <summary>
    /// How an interrupted transfer treats work already on disk. Supplied as a callback
    /// rather than by taking a <c>SettingsService</c> dependency, matching
    /// <see cref="FileConflictResolver"/> above: the setting is read at the moment it
    /// matters, so toggling it takes effect on the next attempt without a restart.
    ///
    /// Defaults to <see cref="ResumeMode.RestartFromScratch"/> — the historical
    /// behaviour — so any caller that does not wire this up is unaffected.
    /// </summary>
    public Func<ResumeMode>? ResumeModeProvider { get; set; }

    /// <summary>
    /// Optional local catalog resolver returning a known numeric App Store ID for
    /// <c>(bundleId, appName)</c> without hitting the network. Wired at startup to
    /// <see cref="CatalogService.ResolveLocalAppStoreId"/> so direct callers of
    /// <see cref="DownloadAsync"/> resolve delisted/renamed apps in &lt;1 ms before falling
    /// back to purchase history or global storefronts.
    /// </summary>
    public Func<string?, string?, long?>? LocalCatalogIdResolver { get; set; }

    /// <summary>
    /// Optional local-only purchase metadata hydrator wired to
    /// <see cref="CatalogService.HydratePurchaseBundleIdsLocalAsync"/> so cached purchase
    /// records receive known <see cref="PurchasedApp.BundleId"/> values before matching.
    /// </summary>
    public Func<IReadOnlyList<PurchasedApp>, CancellationToken, Task>? HydratePurchasesLocalAsync { get; set; }

    private ResumeMode CurrentResumeMode
    {
        get
        {
            try { return ResumeModeProvider?.Invoke() ?? ResumeMode.RestartFromScratch; }
            catch { return ResumeMode.RestartFromScratch; }
        }
    }

    public DownloadService(ToolLocator tools, ProcessRunner runner, HttpClient http, AuthService auth)
    {
        _tools = tools;
        _runner = runner;
        _http = http;
        _auth = auth;
        _auth.AccountChanged += OnAccountChanged;
    }

    private void OnAccountChanged(object? sender, AccountInfo? account)
    {
        var email = account?.Email?.Trim();
        if (string.IsNullOrWhiteSpace(email))
        {
            InvalidatePurchasesCache();
            return;
        }

        lock (_purchasesCacheLock)
        {
            if (!string.Equals(email, _cachedPurchasesEmail, StringComparison.OrdinalIgnoreCase))
                InvalidatePurchasesCache();
        }
    }

    /// <summary>True when the output indicates the Apple ID has no license for the app.</summary>
    public static bool IsLicenseError(string? output) =>
        !string.IsNullOrEmpty(output) && LicenseRequiredRegex().IsMatch(output);

    /// <summary>
    /// Turns raw ipatool output into a localized sentence. ipatool prints Go-level
    /// diagnostics ("dial tcp: lookup p25-buy.itunes.apple.com: no such host"), which
    /// told the user nothing and could never be translated; the raw line still goes to
    /// the log via <see cref="DownloadResult.Detail"/>.
    /// </summary>
    public static string DescribeStoreFailure(string? output, LicenseState license = LicenseState.Unknown)
    {
        if (string.IsNullOrWhiteSpace(output)) return Loc.Get("L.Error.DownloadFailed");

        var lower = output.ToLowerInvariant();

        if (AuthService.IsStoreSessionExpiredError(output)) return Loc.Get("L.Error.SessionExpired");
        if (LicenseRequiredRegex().IsMatch(output))         return Loc.Get("L.Error.NotPurchased");
        // An empty songList (or failureType 5002) is ambiguous: Apple sends it when the
        // account has no license, AND also when an already-owned app hits a stale session,
        // storefront restriction, or unpinned redownload quirk. If the app is already known
        // to be owned, telling the user "not purchased" is misleading — point at the store
        // refusal instead.
        if (lower.Contains("empty songlist") || lower.Contains("failuretype 5002"))
            return license == LicenseState.Owned
                ? Loc.Get("L.Error.NotInStore")
                : Loc.Get("L.Error.NotPurchased");

        if (lower.Contains("no such host") || lower.Contains("dial tcp")
            || lower.Contains("network is unreachable") || lower.Contains("tls handshake")
            || lower.Contains("connection reset") || lower.Contains("connection refused")
            || lower.Contains("timed out") || lower.Contains("i/o timeout") || lower.Contains("timeout"))
            return Loc.Get("L.Error.Network");

        if (lower.Contains("500") || lower.Contains("502") || lower.Contains("503")
            || lower.Contains("504") || lower.Contains("temporarily unavailable")
            || lower.Contains("try again later"))
            return Loc.Get("L.Error.StoreUnavailable");

        if (IsNotInStoreOutput(output)) return Loc.Get("L.Error.NotInStore");

        return Loc.Get("L.Error.DownloadFailed");
    }

    /// <summary>
    /// Whether ipatool's output says the store does not have this app.
    ///
    /// Kept as its own test so the retry path can ask the same question of the raw output.
    /// Matching the localized sentence instead would silently stop working the moment a
    /// translation was reworded.
    /// </summary>
    private static bool IsNotInStoreOutput(string? output)
    {
        if (string.IsNullOrWhiteSpace(output)) return false;

        var lower = output.ToLowerInvariant();
        return lower.Contains("not available") || lower.Contains("no such app")
            || lower.Contains("could not find") || lower.Contains("not found")
            || lower.Contains("item not available") || lower.Contains("invalid item");
    }

    /// <summary>
    /// Whether the active ipatool backend's <c>purchase</c> command accepts <c>-i &lt;appId&gt;</c>.
    /// Both <c>windows_amd64_sap_beta</c> and <c>ipatool v3</c> accept <c>-i</c>; legacy
    /// <c>ipatool v2</c> only defines <c>-b/--bundle-identifier</c> and fails with
    /// <c>unknown shorthand flag: 'i' in -i</c> if passed <c>-i</c>.
    /// </summary>
    private bool SupportsPurchaseByAppId => _tools.UseBetaAppleAuthentication || _tools.IpatoolVersion >= 3;

    /// <summary>
    /// Whether the active ipatool backend's <c>purchase</c> command accepts <c>-f</c>
    /// (bypass storefront lookup for delisted apps). Only supported by <c>windows_amd64_sap_beta</c>;
    /// legacy <c>ipatool v2</c> rejects <c>-f</c> as an unknown shorthand flag.
    /// </summary>
    private bool SupportsForcePurchase => _tools.UseBetaAppleAuthentication;

    /// <summary>
    /// Selects the target flag for ipatool <c>purchase</c> commands. On backends that support
    /// <c>-i</c> (SAP beta and v3+), prefers the numeric App Store ID because it uniquely
    /// identifies the app and still works for apps pulled from the storefront. On legacy v2,
    /// uses <c>-b</c> whenever a bundle ID is available because v2 rejects <c>-i</c>.
    /// </summary>
    private string[] BuildPurchaseTargetArgs(long appId, string? bundleIdentifier)
    {
        if (SupportsPurchaseByAppId)
        {
            return appId > 0
                ? new[] { "-i", appId.ToString() }
                : !string.IsNullOrWhiteSpace(bundleIdentifier)
                    ? new[] { "-b", bundleIdentifier! }
                    : new[] { "-i", appId.ToString() };
        }

        return !string.IsNullOrWhiteSpace(bundleIdentifier)
            ? new[] { "-b", bundleIdentifier! }
            : new[] { "-i", appId.ToString() };
    }

    /// <summary>
    /// Asks ipatool to obtain a license for the app.
    ///
    /// WARNING: this is NOT a read-only probe. ipatool has no "is it owned" query, so
    /// this runs <c>purchase</c>, which performs a full Apple authentication handshake
    /// and acquires the license as a side effect.
    ///
    /// Do NOT call this on the download hot path: <c>download --purchase</c> already
    /// does the same thing, so calling both pays the (multi-second) handshake twice.
    /// Use this only for explicit, user-initiated license checks in the app picker.
    /// </summary>
    public async Task<LicenseState> CheckLicenseAsync(
        long appId, string? bundleIdentifier = null, CancellationToken ct = default)
    {
        try
        {
            var target = BuildPurchaseTargetArgs(appId, bundleIdentifier);

            IpatoolProfile.RepairCookieJar(_tools);

            var result = await _runner.RunAsync(
                _tools.IpatoolPath,
                new[] { "purchase" }.Concat(target).Concat(new[]
                {
                    "--keychain-passphrase", _auth.ActiveKeychainPassphrase,
                    "--format", "json",
                }).ToArray(),
                closeStdin: true,
                workingDirectory: _tools.IpatoolWorkingDirectory,
                environment: _tools.IpatoolEnvironment,
                ct: ct).ConfigureAwait(false);

            if (result.Success) return LicenseState.Owned;

            var output = result.CombinedOutput;

            // Session is stale / keychain unprotected -> bubble up so the UI can re-login.
            if (AuthService.IsStoreSessionExpiredError(output))
                return LicenseState.SessionExpired;

            // "already purchased" style errors also mean the license exists.
            if (AlreadyOwnedRegex().IsMatch(output))
                return LicenseState.Owned;
            if (LicenseRequiredRegex().IsMatch(output) ||
                output.Contains("price", StringComparison.OrdinalIgnoreCase))
                return LicenseState.NotOwned;

            return LicenseState.CheckFailed;
        }
        catch (OperationCanceledException) { throw; }
        catch
        {
            return LicenseState.CheckFailed;
        }
    }

    /// <summary>
    /// Obtains a license for a free app (ipatool purchase). <c>Error</c> is already
    /// localized; <c>SessionExpired</c> tells the caller to route the user to sign-in.
    /// </summary>
    public async Task<(bool Success, string? Error, bool SessionExpired)> PurchaseAsync(
        long appId,
        string? bundleIdentifier = null,
        CancellationToken ct = default)
    {
        var purchaseTarget = BuildPurchaseTargetArgs(appId, bundleIdentifier);
        var cookieRetried = false;
        var forceRetried = false;
        var sessionRenewed = false;
        var useForce = false;

        while (true)
        {
            var purchaseArgs = new List<string> { "purchase" };
            purchaseArgs.AddRange(purchaseTarget);
            if (useForce)
                purchaseArgs.Add("-f");
            purchaseArgs.AddRange(new[]
            {
                "--keychain-passphrase", _auth.ActiveKeychainPassphrase,
                "--format", "json",
            });

            // Same start-up panic as sign-in: without a loadable cookie jar ipatool dies before
            // it asks Apple for the licence, which reads as "this app cannot be downloaded" for
            // exactly those apps the account does not own yet.
            IpatoolProfile.RepairCookieJar(_tools, force: cookieRetried);

            var result = await _runner.RunAsync(
                _tools.IpatoolPath,
                purchaseArgs,
                closeStdin: true,
                workingDirectory: _tools.IpatoolWorkingDirectory,
                environment: _tools.IpatoolEnvironment,
                ct: ct).ConfigureAwait(false);

            var output = result.CombinedOutput;

            if (result.Success)
                return (true, null, false);

            if (!cookieRetried && IpatoolProfile.IsCookieJarFailure(output))
            {
                cookieRetried = true;
                continue;
            }

            if (AuthService.IsStoreSessionExpiredError(output))
            {
                if (!sessionRenewed && _auth.CanReauthenticate)
                {
                    sessionRenewed = true;
                    if (await _auth.TryReauthenticateAsync(ct).ConfigureAwait(false))
                        continue;
                }

                AppLog.Warn($"Purchase {appId}: {SessionExpiredDetail} ({ExtractError(output)})");
                return (false, Loc.Get("L.Error.SessionExpired"), true);
            }

            // "already purchased" style errors also mean the license exists. Checked after
            // session-expiry so messages like "session already expired" are never misread.
            if (AlreadyOwnedRegex().IsMatch(output))
                return (true, null, false);

            // Delisted apps fail the storefront lookup with "app not found"; ipatool's -f flag
            // (SAP beta backend) skips the lookup and calls buyProduct directly.
            if (SupportsForcePurchase && !forceRetried && IsNotInStoreOutput(output))
            {
                forceRetried = true;
                useForce = true;
                AppLog.Info($"Purchase {appId}: app not found in storefront lookup; retrying with -f");
                continue;
            }

            var raw = ExtractError(output);
            AppLog.Warn($"Purchase {appId} failed: {raw}");
            return (false, DescribeStoreFailure(output), false);
        }
    }

    private readonly SemaphoreSlim _purchasesCacheGate = new(1, 1);
    private readonly object _purchasesCacheLock = new();
    private string? _cachedPurchasesEmail;
    private IReadOnlyList<PurchasedApp>? _cachedPurchases;
    private DateTimeOffset _cachedPurchasesAtUtc;
    private static readonly TimeSpan PurchasesCacheTtl = TimeSpan.FromMinutes(15);

    /// <summary>
    /// Fast non-blocking check for already-cached full purchases for the currently signed-in Apple ID.
    /// Returns true immediately (0 ms) when the in-memory cache is warm and valid.
    /// </summary>
    public bool TryGetCachedFullPurchases(out IReadOnlyList<PurchasedApp> apps, out string? accountEmail)
    {
        var email = _auth.CurrentAccount?.Email?.Trim();
        if (_auth.IsAuthenticated && !string.IsNullOrWhiteSpace(email))
        {
            lock (_purchasesCacheLock)
            {
                if (_cachedPurchases is { } cached
                    && string.Equals(_cachedPurchasesEmail, email, StringComparison.OrdinalIgnoreCase)
                    && (DateTimeOffset.UtcNow - _cachedPurchasesAtUtc) < PurchasesCacheTtl)
                {
                    apps = cached;
                    accountEmail = email;
                    return true;
                }
            }
        }

        apps = Array.Empty<PurchasedApp>();
        accountEmail = null;
        return false;
    }

    /// <summary>
    /// Returns the full purchase history (<c>list-purchases --all</c>) for the currently
    /// signed-in Apple ID, reusing a 15-minute in-memory cache per account so cloud-app
    /// matching and downloads do not repeatedly query Apple.
    /// </summary>
    public async Task<(IReadOnlyList<PurchasedApp> Apps, string? AccountEmail, bool Success)>
        GetCachedFullPurchasesAsync(bool forceRefresh = false, CancellationToken ct = default)
    {
        if (!forceRefresh && TryGetCachedFullPurchases(out var fastCached, out var fastEmail))
            return (fastCached, fastEmail, true);

        var email = _auth.CurrentAccount?.Email?.Trim();
        if (!_auth.IsAuthenticated || string.IsNullOrWhiteSpace(email))
            return (Array.Empty<PurchasedApp>(), null, false);

        await _purchasesCacheGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            email = _auth.CurrentAccount?.Email?.Trim();
            if (!_auth.IsAuthenticated || string.IsNullOrWhiteSpace(email))
                return (Array.Empty<PurchasedApp>(), null, false);

            if (!forceRefresh && TryGetCachedFullPurchases(out var lockedCached, out var lockedEmail))
                return (lockedCached, lockedEmail, true);

            var res = await ListPurchasesAsync(includeAllHistory: true, ct).ConfigureAwait(false);
            if (!res.Success)
                return (Array.Empty<PurchasedApp>(), email, false);

            return (res.Apps, email, true);
        }
        finally
        {
            _purchasesCacheGate.Release();
        }
    }

    public void InvalidatePurchasesCache()
    {
        lock (_purchasesCacheLock)
        {
            _cachedPurchasesEmail = null;
            _cachedPurchases = null;
            _cachedPurchasesAtUtc = DateTimeOffset.MinValue;
        }
    }

    /// <summary>
    /// Lists applications purchased by the currently signed-in Apple ID via ipatool-cpp
    /// <c>list-purchases</c>.
    /// </summary>
    /// <param name="includeAllHistory">
    /// False queries the fast default window (last 90 days, which also covers "last 24h");
    /// true passes <c>--all</c> to iterate full purchase history from 2008.
    /// </param>
    public async Task<PurchasesResult> ListPurchasesAsync(
        bool includeAllHistory = false,
        CancellationToken ct = default,
        IProgress<PurchaseLoadProgress>? progress = null)
    {
        if (!File.Exists(_tools.IpatoolPath))
            return PurchasesResult.Fail(Loc.Get("L.Error.ToolFailure"), $"Missing {_tools.IpatoolPath}");

        var requestEmail = _auth.CurrentAccount?.Email?.Trim();
        var sw = System.Diagnostics.Stopwatch.StartNew();

        if (includeAllHistory)
        {
            var rangeResult = await ListPurchasesByYearAsync(requestEmail, sw, progress, ct).ConfigureAwait(false);
            if (rangeResult is not null)
                return rangeResult;
            // null signals that --range is unsupported by the active backend; fall back to --all.
        }

        progress?.Report(new PurchaseLoadProgress(
            IsAllHistory: includeAllHistory,
            CurrentYear: null,
            CompletedYears: 0,
            TotalYears: 1,
            LoadedCount: 0,
            Elapsed: sw.Elapsed,
            Phase: "fetching"));

        var args = new List<string> { "list-purchases" };
        if (includeAllHistory)
            args.Add("--all");
        args.AddRange(new[]
        {
            "--keychain-passphrase", _auth.ActiveKeychainPassphrase,
            "--format", "json",
        });

        var sessionRenewed = false;

        for (var attempt = 0; attempt < 2; attempt++)
        {
            IpatoolProfile.RepairCookieJar(_tools, force: attempt > 0);

            var result = await _runner.RunAsync(
                _tools.IpatoolPath,
                args,
                closeStdin: true,
                workingDirectory: _tools.IpatoolWorkingDirectory,
                environment: _tools.IpatoolEnvironment,
                ct: ct).ConfigureAwait(false);

            var output = result.CombinedOutput;

            if (!result.Success && IpatoolProfile.IsCookieJarFailure(output) && attempt == 0)
                continue;

            if (!result.Success && IsUnsupportedPurchasesCommand(output))
            {
                AppLog.Warn($"list-purchases is unsupported by active backend: {ExtractError(output)}");
                return PurchasesResult.Fail(Loc.Get("L.Direct.Purchases.UnsupportedBackend"), output);
            }

            if (IsPurchasesSessionExpired(output))
            {
                if (!sessionRenewed && _auth.CanReauthenticate)
                {
                    sessionRenewed = true;
                    if (await _auth.TryReauthenticateAsync(ct).ConfigureAwait(false))
                    {
                        attempt--;
                        continue;
                    }
                }

                AppLog.Warn($"list-purchases: {SessionExpiredDetail} ({ExtractError(output)})");
                return PurchasesResult.Expired(output);
            }

            if (!result.Success)
            {
                var raw = ExtractError(output);
                AppLog.Warn($"list-purchases failed: {raw}");
                var msg = DescribeStoreFailure(output);
                if (msg == Loc.Get("L.Error.DownloadFailed"))
                    msg = Loc.Get("L.Direct.Purchases.LoadFailed");
                return PurchasesResult.Fail(msg, output);
            }

            try
            {
                var apps = ParsePurchasesJson(output);
                progress?.Report(new PurchaseLoadProgress(
                    IsAllHistory: includeAllHistory,
                    CurrentYear: null,
                    CompletedYears: 1,
                    TotalYears: 1,
                    LoadedCount: apps.Count,
                    Elapsed: sw.Elapsed,
                    Phase: "done"));
                AppLog.Info($"list-purchases{(includeAllHistory ? " (--all)" : "")}: loaded {apps.Count} app(s)");
                if (includeAllHistory)
                    CacheFullPurchasesIfActiveAccount(requestEmail, apps);
                return PurchasesResult.Ok(apps);
            }
            catch (JsonException ex)
            {
                AppLog.Warn($"list-purchases JSON parse failed: {ex.Message}");
                return PurchasesResult.Fail(Loc.Get("L.Direct.Purchases.LoadFailed"), output);
            }
        }

        return PurchasesResult.Fail(Loc.Get("L.Direct.Purchases.LoadFailed"));
    }

    private void CacheFullPurchasesIfActiveAccount(string? requestEmail, IReadOnlyList<PurchasedApp> apps)
    {
        var activeEmail = _auth.CurrentAccount?.Email?.Trim();
        if (!string.IsNullOrWhiteSpace(requestEmail)
            && string.Equals(activeEmail, requestEmail, StringComparison.OrdinalIgnoreCase))
        {
            lock (_purchasesCacheLock)
            {
                _cachedPurchasesEmail = activeEmail;
                _cachedPurchases = apps;
                _cachedPurchasesAtUtc = DateTimeOffset.UtcNow;
            }
        }
    }

    /// <summary>
    /// Queries full purchase history one calendar year at a time (<c>--range YEAR-all</c>)
    /// from the current year down to 2008 so the UI gets real year-by-year progress and
    /// live item counts instead of waiting silently for a 5–10 minute <c>--all</c> run.
    /// Returns <c>null</c> only if the backend does not support <c>--range</c>.
    /// </summary>
    private async Task<PurchasesResult?> ListPurchasesByYearAsync(
        string? requestEmail,
        System.Diagnostics.Stopwatch sw,
        IProgress<PurchaseLoadProgress>? progress,
        CancellationToken ct)
    {
        const int firstYear = 2008;
        var currentYear = Math.Max(firstYear, DateTime.UtcNow.Year);
        var totalYears = currentYear - firstYear + 1;
        var merged = new Dictionary<long, PurchasedApp>();
        var anyYearSucceeded = false;
        var failedYears = 0;
        var consecutiveNetworkFailures = 0;
        var abortedEarly = false;
        var sessionRenewed = false;
        PurchasesResult? lastFailure = null;

        for (var i = 0; i < totalYears; i++)
        {
            ct.ThrowIfCancellationRequested();
            var year = currentYear - i;

            progress?.Report(new PurchaseLoadProgress(
                IsAllHistory: true,
                CurrentYear: year,
                CompletedYears: i,
                TotalYears: totalYears,
                LoadedCount: merged.Count,
                Elapsed: sw.Elapsed,
                Phase: "year"));

            var args = new List<string>
            {
                "list-purchases",
                "--range", $"{year}-all",
                "--keychain-passphrase", _auth.ActiveKeychainPassphrase,
                "--format", "json",
            };

            var yearDone = false;
            var yearRateLimited = false;
            var yearHardNetworkFailure = false;
            var yearUnsupported = false;
            for (var attempt = 0; attempt < 2 && !yearDone; attempt++)
            {
                IpatoolProfile.RepairCookieJar(_tools, force: attempt > 0);

                var result = await _runner.RunAsync(
                    _tools.IpatoolPath,
                    args,
                    closeStdin: true,
                    workingDirectory: _tools.IpatoolWorkingDirectory,
                    environment: _tools.IpatoolEnvironment,
                    quiet: true,
                    ct: ct).ConfigureAwait(false);

                var output = result.CombinedOutput;

                if (!result.Success && IpatoolProfile.IsCookieJarFailure(output) && attempt == 0)
                    continue;

                if (!result.Success && IsUnsupportedPurchasesCommand(output))
                {
                    if (!anyYearSucceeded && i == 0)
                    {
                        AppLog.Info("list-purchases --range is unsupported by active backend; falling back to --all.");
                        return null;
                    }
                    lastFailure = PurchasesResult.Fail(Loc.Get("L.Direct.Purchases.UnsupportedBackend"), output);
                    yearUnsupported = true;
                    break;
                }

                if (IsPurchasesSessionExpired(output))
                {
                    if (!sessionRenewed && _auth.CanReauthenticate)
                    {
                        sessionRenewed = true;
                        if (await _auth.TryReauthenticateAsync(ct).ConfigureAwait(false))
                        {
                            attempt--;
                            continue;
                        }
                    }

                    AppLog.Warn($"list-purchases ({year}): {SessionExpiredDetail} ({ExtractError(output)})");
                    return PurchasesResult.Expired(output);
                }

                if (!result.Success)
                {
                    var raw = ExtractError(output);
                    if (IsRateLimitFailure(output))
                    {
                        AppLog.Warn($"list-purchases ({year}) rate-limited: {raw}");
                        lastFailure = PurchasesResult.Fail(DescribeStoreFailure(output), output);
                        yearRateLimited = true;
                        break;
                    }

                    if (attempt == 0 && IpatoolProfile.IsTransientAuthFailure(output))
                        continue;

                    yearHardNetworkFailure = IsHardNetworkFailure(output);
                    AppLog.Warn($"list-purchases ({year}) failed: {raw}");
                    var msg = DescribeStoreFailure(output);
                    if (msg == Loc.Get("L.Error.DownloadFailed"))
                        msg = Loc.Get("L.Direct.Purchases.LoadFailed");
                    lastFailure = PurchasesResult.Fail(msg, output);
                    break;
                }

                try
                {
                    var yearApps = ParsePurchasesJson(output);
                    foreach (var app in yearApps)
                    {
                        if (!merged.TryGetValue(app.AppStoreId, out var existing)
                            || (app.PurchaseDate ?? DateTimeOffset.MinValue) >= (existing.PurchaseDate ?? DateTimeOffset.MinValue))
                        {
                            merged[app.AppStoreId] = app;
                        }
                    }
                    anyYearSucceeded = true;
                    yearDone = true;
                }
                catch (JsonException ex)
                {
                    AppLog.Warn($"list-purchases ({year}) JSON parse failed: {ex.Message}");
                    lastFailure = PurchasesResult.Fail(Loc.Get("L.Direct.Purchases.LoadFailed"), output);
                    break;
                }
            }

            if (yearDone)
            {
                consecutiveNetworkFailures = 0;
            }
            else
            {
                failedYears++;
                if (yearUnsupported || yearRateLimited)
                {
                    abortedEarly = true;
                    break;
                }
                if (yearHardNetworkFailure)
                {
                    consecutiveNetworkFailures++;
                    if (consecutiveNetworkFailures >= 2)
                    {
                        AppLog.Warn("list-purchases: aborting yearly scan after consecutive network failures.");
                        abortedEarly = true;
                        break;
                    }
                }
                else
                {
                    consecutiveNetworkFailures = 0;
                }
            }

            progress?.Report(new PurchaseLoadProgress(
                IsAllHistory: true,
                CurrentYear: year,
                CompletedYears: i + 1,
                TotalYears: totalYears,
                LoadedCount: merged.Count,
                Elapsed: sw.Elapsed,
                Phase: "year"));
        }

        if (!anyYearSucceeded)
            return lastFailure ?? PurchasesResult.Fail(Loc.Get("L.Direct.Purchases.LoadFailed"));

        var finalApps = merged.Values
            .OrderByDescending(a => a.PurchaseDate ?? DateTimeOffset.MinValue)
            .ThenBy(a => a.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        AppLog.Info($"list-purchases (--all via yearly ranges): loaded {finalApps.Count} app(s) in {sw.Elapsed.TotalSeconds:0.1}s (failedYears={failedYears}, abortedEarly={abortedEarly})");
        // Only cache as full history when every year succeeded, so a transient error on one
        // year never poisons the 15-minute cache or cloud-app ownership matching.
        if (failedYears == 0 && !abortedEarly)
            CacheFullPurchasesIfActiveAccount(requestEmail, finalApps);
        return PurchasesResult.Ok(finalApps);
    }

    private static bool IsRateLimitFailure(string? output)
    {
        if (string.IsNullOrWhiteSpace(output)) return false;
        var lower = output.ToLowerInvariant();
        return lower.Contains("http 429")
            || lower.Contains("status 429")
            || lower.Contains("too many requests")
            || lower.Contains("rate limit");
    }

    private static bool IsHardNetworkFailure(string? output)
    {
        if (string.IsNullOrWhiteSpace(output)) return false;
        var lower = output.ToLowerInvariant();
        return lower.Contains("no such host")
            || lower.Contains("could not resolve host")
            || lower.Contains("connection refused")
            || lower.Contains("network is unreachable")
            || lower.Contains("ssl connect error");
    }

    private static bool IsUnsupportedPurchasesCommand(string? output)
    {
        if (string.IsNullOrWhiteSpace(output)) return false;
        var lower = output.ToLowerInvariant();
        return lower.Contains("unknown command")
            || lower.Contains("invalid command")
            || lower.Contains("unknown flag");
    }

    private static bool IsPurchasesSessionExpired(string? output)
        => AuthService.IsStoreSessionExpiredError(output);

    private static readonly HashSet<string> NonAppPurchaseKinds = new(StringComparer.OrdinalIgnoreCase)
    {
        "song",
        "album",
        "music-video",
        "musicvideo",
        "feature-movie",
        "movie",
        "tv-episode",
        "tv-season",
        "ebook",
        "book",
        "audiobook",
        "podcast",
        "podcast-episode",
        "ringtone",
        "tone",
    };

    /// <summary>
    /// Parses JSON output produced by <c>ipatool list-purchases --format json</c>.
    /// Tolerates log lines before/after the JSON payload, numeric or string IDs/prices,
    /// and deduplicates repeated entries keeping the most recent purchase date.
    /// </summary>
    public static IReadOnlyList<PurchasedApp> ParsePurchasesJson(string output)
    {
        if (string.IsNullOrWhiteSpace(output))
            return Array.Empty<PurchasedApp>();

        var payload = ExtractJsonPayload(output);
        if (payload is null)
            return Array.Empty<PurchasedApp>();

        using var doc = JsonDocument.Parse(payload);
        var root = doc.RootElement;

        JsonElement listElement;
        if (root.ValueKind == JsonValueKind.Array)
        {
            listElement = root;
        }
        else if (root.ValueKind == JsonValueKind.Object)
        {
            if (root.TryGetProperty("apps", out var appsProp) && appsProp.ValueKind == JsonValueKind.Array)
                listElement = appsProp;
            else if (root.TryGetProperty("purchases", out var purchasesProp) && purchasesProp.ValueKind == JsonValueKind.Array)
                listElement = purchasesProp;
            else
                return Array.Empty<PurchasedApp>();
        }
        else
        {
            return Array.Empty<PurchasedApp>();
        }

        var byId = new Dictionary<long, PurchasedApp>();

        foreach (var item in listElement.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;

            var kind = ReadJsonString(item, "kind");
            if (!string.IsNullOrWhiteSpace(kind) && NonAppPurchaseKinds.Contains(kind.Trim()))
                continue;

            var id = ReadJsonLong(item, "id", "item-id", "itemId", "appId", "app_id", "trackId", "salableAdamId");
            if (id <= 0) continue;

            var name = ReadJsonString(item, "name", "item-name", "item-title", "title");
            if (string.IsNullOrWhiteSpace(name))
                name = id.ToString(CultureInfo.InvariantCulture);

            var price = ReadJsonPrice(item, "price");
            var date = ReadJsonDate(item, "purchaseDate", "purchase-date", "purchase_date", "invoice-date");
            var bundleId = ReadJsonString(item, "bundleId", "bundleID", "bundle_id", "bundleIdentifier");
            var version = ReadJsonString(item, "version");
            var developer = ReadJsonString(item, "developer", "artistName", "sellerName");

            var candidate = new PurchasedApp
            {
                AppStoreId = id,
                Name = name.Trim(),
                BundleId = bundleId,
                Developer = developer,
                Version = version,
                Price = price,
                Kind = kind,
                PurchaseDate = date,
            };

            if (byId.TryGetValue(id, out var existing))
            {
                var keepNewDate = candidate.PurchaseDate is not null
                    && (existing.PurchaseDate is null || candidate.PurchaseDate > existing.PurchaseDate);
                byId[id] = new PurchasedApp
                {
                    AppStoreId = id,
                    Name = !string.IsNullOrWhiteSpace(candidate.Name) ? candidate.Name : existing.Name,
                    BundleId = candidate.BundleId ?? existing.BundleId,
                    Developer = candidate.Developer ?? existing.Developer,
                    Version = candidate.Version ?? existing.Version,
                    Price = candidate.Price ?? existing.Price,
                    Kind = candidate.Kind ?? existing.Kind,
                    PurchaseDate = keepNewDate ? candidate.PurchaseDate : existing.PurchaseDate,
                };
            }
            else
            {
                byId[id] = candidate;
            }
        }

        return byId.Values
            .OrderByDescending(p => p.PurchaseDate ?? DateTimeOffset.MinValue)
            .ThenBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    private static string? ExtractJsonPayload(string output)
    {
        var trimmed = output.Trim();
        if (trimmed.StartsWith('{') || trimmed.StartsWith('['))
        {
            try
            {
                using var _ = JsonDocument.Parse(trimmed);
                return trimmed;
            }
            catch (JsonException) { }
        }

        // Try line-by-line JSON first (handles "[info] ..." prefix lines followed by JSON array/object).
        foreach (var rawLine in output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
        {
            var line = rawLine.Trim();
            if (!(line.StartsWith('{') || line.StartsWith('['))) continue;
            try
            {
                using var _ = JsonDocument.Parse(line);
                return line;
            }
            catch (JsonException) { }
        }

        // Multi-line JSON surrounded by noisy output: try whichever bracket starts earlier first.
        var objStart = output.IndexOf('{');
        var objEnd = output.LastIndexOf('}');
        var arrStart = output.IndexOf('[');
        var arrEnd = output.LastIndexOf(']');

        var candidates = new List<(int Start, string Slice)>(2);
        if (arrStart >= 0 && arrEnd > arrStart)
            candidates.Add((arrStart, output[arrStart..(arrEnd + 1)]));
        if (objStart >= 0 && objEnd > objStart)
            candidates.Add((objStart, output[objStart..(objEnd + 1)]));

        foreach (var (_, slice) in candidates.OrderBy(c => c.Start))
        {
            try
            {
                using var _ = JsonDocument.Parse(slice);
                return slice;
            }
            catch (JsonException) { }
        }

        return candidates.Count > 0 ? candidates.OrderBy(c => c.Start).First().Slice : null;
    }

    private static string? ReadJsonString(JsonElement obj, params string[] names)
    {
        foreach (var name in names)
        {
            if (!obj.TryGetProperty(name, out var prop)) continue;
            if (prop.ValueKind == JsonValueKind.String)
            {
                var s = prop.GetString();
                if (!string.IsNullOrWhiteSpace(s)) return s.Trim();
            }
        }
        return null;
    }

    private static long ReadJsonLong(JsonElement obj, params string[] names)
    {
        foreach (var name in names)
        {
            if (!obj.TryGetProperty(name, out var prop)) continue;
            if (prop.ValueKind == JsonValueKind.Number && prop.TryGetInt64(out var n) && n > 0)
                return n;
            if (prop.ValueKind == JsonValueKind.String
                && long.TryParse(prop.GetString()?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
                && parsed > 0)
                return parsed;
        }
        return 0;
    }

    private static string? ReadJsonPrice(JsonElement obj, string name)
    {
        if (!obj.TryGetProperty(name, out var prop)) return null;
        return prop.ValueKind switch
        {
            JsonValueKind.String => string.IsNullOrWhiteSpace(prop.GetString()) ? null : prop.GetString()!.Trim(),
            JsonValueKind.Number => prop.TryGetDecimal(out var d)
                ? d.ToString(CultureInfo.InvariantCulture)
                : prop.GetRawText(),
            _ => null,
        };
    }

    /// <summary>
    /// Parses date strings and Unix timestamps returned by ipatool / Apple commerce APIs,
    /// including ISO-8601 values and Apple's `"yyyy-MM-dd HH:mm:ss Etc/GMT"` format.
    /// </summary>
    public static DateTimeOffset? ParsePurchaseDate(string? raw)
    {
        var s = raw?.Trim();
        if (string.IsNullOrEmpty(s)) return null;

        if (s.All(char.IsAsciiDigit) && long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var ts) && ts > 0)
        {
            try
            {
                return ts > 10_000_000_000L
                    ? DateTimeOffset.FromUnixTimeMilliseconds(ts)
                    : DateTimeOffset.FromUnixTimeSeconds(ts);
            }
            catch { }
        }

        if (DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AllowWhiteSpaces, out var dt))
            return dt;

        // Apple commerce APIs frequently emit "<date> <time> <IANA/TZ>" such as
        // "2026-11-28 14:22:10 Etc/GMT" or "2026-11-28 14:22:10 America/Los_Angeles".
        var lastSpace = s.LastIndexOf(' ');
        if (lastSpace <= 0 || lastSpace >= s.Length - 1) return null;

        var datePart = s[..lastSpace].Trim();
        var tzToken = s[(lastSpace + 1)..].Trim();

        if (!DateTime.TryParse(datePart, CultureInfo.InvariantCulture,
                DateTimeStyles.AllowWhiteSpaces, out var naive))
            return null;

        if (TryResolveTimeZoneOffset(tzToken, naive, out var offset))
        {
            var unspecified = DateTime.SpecifyKind(naive, DateTimeKind.Unspecified);
            return new DateTimeOffset(unspecified, offset);
        }

        return null;
    }

    private static bool TryResolveTimeZoneOffset(string tzToken, DateTime localWallTime, out TimeSpan offset)
    {
        if (tzToken.Equals("Etc/GMT", StringComparison.OrdinalIgnoreCase)
            || tzToken.Equals("Etc/UTC", StringComparison.OrdinalIgnoreCase)
            || tzToken.Equals("Etc/Greenwich", StringComparison.OrdinalIgnoreCase)
            || tzToken.Equals("Etc/UCT", StringComparison.OrdinalIgnoreCase)
            || tzToken.Equals("Etc/Universal", StringComparison.OrdinalIgnoreCase)
            || tzToken.Equals("Etc/Zulu", StringComparison.OrdinalIgnoreCase)
            || tzToken.Equals("GMT", StringComparison.OrdinalIgnoreCase)
            || tzToken.Equals("UTC", StringComparison.OrdinalIgnoreCase)
            || tzToken.Equals("UT", StringComparison.OrdinalIgnoreCase)
            || tzToken.Equals("Z", StringComparison.OrdinalIgnoreCase))
        {
            offset = TimeSpan.Zero;
            return true;
        }

        if (TimeZoneInfo.TryFindSystemTimeZoneById(tzToken, out var tz))
        {
            var unspecified = DateTime.SpecifyKind(localWallTime, DateTimeKind.Unspecified);
            offset = tz.GetUtcOffset(unspecified);
            return true;
        }

        var usAbbrevHours = tzToken.ToUpperInvariant() switch
        {
            "PST" => -8,
            "PDT" or "MST" => -7,
            "MDT" or "CST" => -6,
            "CDT" or "EST" => -5,
            "EDT" => -4,
            _ => int.MinValue
        };
        if (usAbbrevHours != int.MinValue)
        {
            offset = TimeSpan.FromHours(usAbbrevHours);
            return true;
        }

        // Handle "GMT+3" / "UTC-05:00" style suffixes if the OS timezone table omits them.
        var prefixLen = tzToken.StartsWith("GMT", StringComparison.OrdinalIgnoreCase)
            || tzToken.StartsWith("UTC", StringComparison.OrdinalIgnoreCase)
            ? 3
            : 0;
        if (prefixLen > 0 && tzToken.Length > prefixLen)
        {
            var rest = tzToken[prefixLen..];
            var sign = rest[0] == '+' ? 1 : rest[0] == '-' ? -1 : 0;
            if (sign != 0)
            {
                var magnitude = rest[1..];
                if (int.TryParse(magnitude, NumberStyles.Integer, CultureInfo.InvariantCulture, out var hours)
                    && hours is >= 0 and <= 14)
                {
                    offset = TimeSpan.FromHours(sign * hours);
                    return true;
                }
                if (TimeSpan.TryParseExact(magnitude, new[] { @"h\:mm", @"hh\:mm" }, CultureInfo.InvariantCulture, out var span)
                    && span <= TimeSpan.FromHours(14))
                {
                    offset = sign < 0 ? -span : span;
                    return true;
                }
            }
        }

        offset = default;
        return false;
    }

    private static DateTimeOffset? ReadJsonDate(JsonElement obj, params string[] names)
    {
        foreach (var name in names)
        {
            if (!obj.TryGetProperty(name, out var prop)) continue;
            if (prop.ValueKind == JsonValueKind.String)
            {
                var dt = ParsePurchaseDate(prop.GetString());
                if (dt is not null) return dt;
            }
            else if (prop.ValueKind == JsonValueKind.Number && prop.TryGetInt64(out var ts) && ts > 0)
            {
                try
                {
                    return ts > 10_000_000_000L
                        ? DateTimeOffset.FromUnixTimeMilliseconds(ts)
                        : DateTimeOffset.FromUnixTimeSeconds(ts);
                }
                catch { }
            }
        }
        return null;
    }

    /// <summary>
    /// Downloads the IPA, reporting live progress.
    /// Output file: Name_AppID_Version.ipa
    ///
    /// Transient network failures and dead sockets are retried up to
    /// <see cref="MaxAttempts"/> times; auth/license errors fail immediately.
    /// </summary>
    /// <param name="destinationFolder">
    /// Folder to save into. When null the managed Apps folder is used (queue downloads).
    /// The direct download screen passes a user-chosen folder here.
    /// </param>
    public async Task<DownloadResult> DownloadAsync(
        AppEntry app,
        bool autoPurchase = true,
        IProgress<DownloadProgress>? progress = null,
        string? destinationFolder = null,
        CancellationToken ct = default,
        string? fileNameOverride = null)
    {
        _tools.EnsureFolders();

        var targetFolder = string.IsNullOrWhiteSpace(destinationFolder)
            ? _tools.AppsFolder
            : destinationFolder!;

        // Creating the destination up front turns "folder was deleted / not writable"
        // into an error before the Apple handshake, instead of after a full transfer.
        try
        {
            Directory.CreateDirectory(targetFolder);
        }
        catch (Exception ex)
        {
            return DownloadResult.Fail(
                Loc.Format("L.Error.FolderUnusable", targetFolder, ex.Message), ex.ToString());
        }

        // When an app arrives without a numeric AppStoreId (common on modern iOS where
        // installation_proxy omits iTunesMetadata, and for delisted apps absent from the
        // regional App Store), resolve the numeric ID from the warm purchase history cache,
        // the local catalog, global storefronts, or cold purchase history BEFORE building
        // the output path or calling ipatool. Calling `ipatool download -i <AppStoreId>`
        // works for delisted apps the exact same way Direct Download does, whereas
        // `-b <bundleId>` fails with "app not found".
        long? resolvedAppStoreId = null;
        var resolvedSource = ResolvedIdSource.None;
        if (app.AppStoreId <= 0 && (!string.IsNullOrWhiteSpace(app.BundleId) || !string.IsNullOrWhiteSpace(app.Name)))
        {
            var (resolved, source) = await TryResolveMissingAppStoreIdAsync(app, ct).ConfigureAwait(false);
            if (resolved.AppStoreId > 0)
            {
                resolvedAppStoreId = resolved.AppStoreId;
                resolvedSource = source;
                app = resolved;
            }
        }

        var outputPath = BuildOutputPath(app, targetFolder, fileNameOverride);

        // ---- Existing file? Ask before touching it. --------------------------------
        // Historically the download simply deleted whatever sat at this path (see
        // TryDeleteStaleFiles below), so re-downloading an app destroyed the copy the
        // user already had — and if the new attempt then failed, both were gone.
        //
        // replaceTarget != null means "the user agreed to overwrite this path". Even
        // then the transfer runs to a fresh, unique file first and only swaps at the
        // very end, so a failed download can never take the old file with it.
        // In "keep partial files" mode, a complete and correctly licensed archive that is
        // already sitting at the destination is the finished job — hand it straight back.
        // This is what makes an interrupted batch cheap to resume: apps that made it to
        // disk before the program was closed are not downloaded a second time, and no
        // conflict prompt appears for a file the user is not really replacing.
        if (CurrentResumeMode == ResumeMode.KeepPartialFiles
            && TryReuseExistingArchive(app, outputPath) is { } reused)
        {
            progress?.Report(new DownloadProgress(
                100, reused.Length, reused.Length, 0, DownloadPhase.Transferring, TimeSpan.Zero, 1));
            return DownloadResult.Ok(reused.FullName).WithResolvedAppStoreId(resolvedAppStoreId);
        }

        string? replaceTarget = null;
        if (File.Exists(outputPath)
            && IpaLicense.BelongsToAnotherAccount(outputPath, _auth.CurrentAccount?.Email, out var otherAccount))
        {
            // The file in the way belongs to a different Apple ID, which is precisely why a
            // download was started for it in the first place. Asking "this file already
            // exists, replace it?" would be a question about a file the user is not
            // replacing, once per app, in the middle of a queue run. Keep both silently: the
            // other account's copy is still theirs to install, so it is not ours to delete.
            AppLog.Info($"'{Path.GetFileName(outputPath)}' is licensed to {otherAccount}; " +
                        "keeping it and downloading a separate copy for this account.");
            outputPath = MakeUniquePath(outputPath);
        }
        else if (File.Exists(outputPath))
        {
            var decision = await ResolveConflictAsync(app, outputPath, ct).ConfigureAwait(false);
            switch (decision)
            {
                case FileConflictDecision.Cancel:
                    return DownloadResult.Fail(
                        Loc.Format("L.Error.FileExists", Path.GetFileName(outputPath)));

                case FileConflictDecision.Replace:
                    replaceTarget = outputPath;
                    outputPath = MakeUniquePath(outputPath);
                    break;

                default: // KeepBoth
                    outputPath = MakeUniquePath(outputPath);
                    break;
            }
        }

        // Stage temp files on the SAME volume as the destination. Two wins:
        //   1. The poller knows where to look, so progress works regardless of where
        //      ipatool chooses to buffer.
        //   2. ipatool's final move becomes a rename instead of a full-size cross-volume
        //      copy (which on a 2 GB IPA with %TEMP% on C: and Apps on D: adds a long,
        //      completely silent tail after the download "finishes").
        //
        // This derives from the *destination*, not from AppsFolder: with a user-chosen
        // folder on another drive, staging under AppsFolder would put the temp file on
        // the wrong volume and bring that silent cross-volume copy straight back.
        // Isolated per-app so concurrent downloads never delete or probe each other's staging files.
        var stagingKey = app.AppStoreId > 0
            ? app.AppStoreId.ToString()
            : (!string.IsNullOrWhiteSpace(app.BundleId) ? app.BundleId : Guid.NewGuid().ToString("N"));
        var safeStagingKey = string.Join("_", stagingKey.Split(Path.GetInvalidFileNameChars()));
        var stagingBase = NativePathHelper.IsOneDrivePath(targetFolder)
            ? NativePathHelper.GetSafeLocalAsciiDirectory()
            : Path.Combine(targetFolder, ".staging");
        var stagingDir = Path.Combine(stagingBase, safeStagingKey);
        try { Directory.CreateDirectory(stagingDir); } catch { /* fall back to system temp */ }

        // Kick off the catalog size lookup once, shared across attempts. The progress
        // bar itself reports the authoritative total, so this is only a seed used
        // during the first seconds (and never blocks the start).
        var sizeHint = new long[] { app.FileSizeBytes ?? 0L };
        // No longer gated on a store id: an app known only by bundle identifier has both a
        // learned size and an Apple lookup available to it now, and those are the only two
        // sources a repacked entry ever has.
        if (sizeHint[0] <= 0)
        {
            // A copy already on disk is the last resort, and the only one that works for
            // apps Apple has pulled from every storefront (mail.ru and the like): the
            // catalog entry is gone, so the lookup answers nothing, and Apple's download
            // carries no Content-Length either. Seed only - the progress bar supersedes it
            // as soon as it prints a real total, and an overshoot throws it away instead of
            // pinning the bar just short of the end.
            var onDisk = TrySizeOfExistingCopy(app);
            if (onDisk > 0)
            {
                Volatile.Write(ref sizeHint[0], onDisk);
                AppLog.Info($"size: seeded from an existing copy ({onDisk / 1048576.0:F1}MB)");
            }

            _ = Task.Run(async () =>
            {
                var looked = await TryLookupFileSizeAsync(app, ct).ConfigureAwait(false);
                if (looked > 0)
                {
                    Volatile.Write(ref sizeHint[0], looked);
                    app.FileSizeBytes = looked;
                }
            }, ct);
        }

        string? lastError = null;
        var attempts = Math.Max(1, MaxAttempts);

        // One clock for the whole download, started before the first Apple handshake.
        // The per-attempt loop has its own start time, but every report made *between*
        // attempts used to send TimeSpan.Zero, which reset the "connecting for Ns"
        // counter in the UI and made a slow handshake look frozen at 0s. Reporting
        // against this instead keeps the elapsed time monotonic across renewals,
        // bundle-id fallbacks and back-off waits.
        var downloadStartedUtc = DateTimeOffset.UtcNow;

        // Reports the connecting phase with a live elapsed time, so a long store
        // handshake reads as activity rather than a stalled bar.
        void ReportConnecting(int attemptNumber) => progress?.Report(new DownloadProgress(
            0, 0, Volatile.Read(ref sizeHint[0]), 0, DownloadPhase.Connecting,
            DateTimeOffset.UtcNow - downloadStartedUtc, attemptNumber));

        // Announce the handshake immediately. Until the first ipatool output arrives the
        // reporter loop below has not started, so without this the UI sat on whatever
        // the previous item left behind for the first seconds of every download.
        ReportConnecting(1);

        // Guards the bundle-id fallback below so it is attempted once, not on every retry.
        var triedBundleId = false;

        // Guards the cold purchase-history fallback when a heuristic local/global ID failed.
        var triedPurchaseFallback = false;

        // Guards the silent re-login below, likewise once per download.
        var sessionRenewed = false;

        for (var attempt = 1; attempt <= attempts; attempt++)
        {
            ct.ThrowIfCancellationRequested();

            var (result, transient) = await DownloadOnceAsync(
                app, outputPath, stagingDir, autoPurchase, sizeHint, progress, attempt, ct).ConfigureAwait(false);

            // The swap happens only now, with a complete file in hand.
            if (result.Success) return FinishReplace(result, replaceTarget).WithResolvedAppStoreId(resolvedAppStoreId);

            lastError = result.Error;

            // If a heuristic ID (from the local catalog or global storefront) failed with
            // "app not found" and the purchase cache wasn't warm yet, consult the signed-in
            // Apple ID's full purchase history once before falling back to `-b <bundleId>`.
            if (!triedPurchaseFallback
                && resolvedSource is ResolvedIdSource.LocalCatalog or ResolvedIdSource.GlobalStorefront
                && !result.SessionExpired
                && !result.LicenseRequired
                && IsNotInStoreOutput(result.Detail)
                && _auth.IsAuthenticated
                && !TryGetCachedFullPurchases(out _, out _))
            {
                triedPurchaseFallback = true;
                var purchased = await TryResolveFromColdPurchasesAsync(app, ct).ConfigureAwait(false);
                if (purchased is not null && purchased.AppStoreId > 0 && purchased.AppStoreId != app.AppStoreId)
                {
                    AppLog.Info(
                        $"download: heuristic id {app.AppStoreId} was refused; retrying with " +
                        $"purchased id {purchased.AppStoreId} for '{app.Name}'");
                    app = purchased;
                    resolvedAppStoreId = purchased.AppStoreId;
                    resolvedSource = ResolvedIdSource.PurchaseHistory;

                    var (purchaseRetry, purchaseTransient) = await DownloadOnceAsync(
                        app, outputPath, stagingDir, autoPurchase, sizeHint, progress, attempt, ct)
                        .ConfigureAwait(false);

                    if (purchaseRetry.Success)
                        return FinishReplace(purchaseRetry, replaceTarget).WithResolvedAppStoreId(resolvedAppStoreId);

                    result = purchaseRetry;
                    transient = purchaseTransient;
                    lastError = result.Error;
                }
            }

            // The store refused the numeric id, but the app has a bundle identifier we have
            // not tried yet. Worth one last go, though only as a long shot: resolving a
            // bundle identifier searches the storefront catalog, so it cannot rescue an app
            // pulled from sale - it only helps when the id the device reported is stale and
            // the app is still listed. Hence the original error is the one reported.
            if (!triedBundleId && ShouldRetryByBundleId(result, app))
            {
                triedBundleId = true;
                AppLog.Info($"download: id {app.AppStoreId} was refused; retrying as {app.BundleId}");

                var byBundle = new AppEntry
                {
                    Name = app.Name,
                    // Zero is what steers the argument builder onto "-b".
                    AppStoreId = 0,
                    BundleId = app.BundleId,
                    LatestVersion = app.LatestVersion,
                    FileSizeBytes = app.FileSizeBytes,
                };

                var (retry, _) = await DownloadOnceAsync(
                    byBundle, outputPath, stagingDir, autoPurchase, sizeHint, progress, attempt, ct)
                    .ConfigureAwait(false);

                // Do NOT attach the rejected resolvedAppStoreId when the bundle-id retry
                // succeeded: that ID was just refused by Apple and must not be marked owned.
                if (retry.Success) return FinishReplace(retry, replaceTarget);

                // Keep the numeric-id error: that request named the exact app, so its
                // verdict says why the download failed. The bundle-id attempt can only ever
                // add "not found", which would bury the real reason.
                return resolvedSource == ResolvedIdSource.PurchaseHistory || result.LicenseRequired
                    ? result.WithResolvedAppStoreId(resolvedAppStoreId)
                    : result;
            }

            // Apple expired the token mid-session. When the credentials from this session's
            // sign-in are still in memory, renew it and carry on rather than failing the app
            // and sending the user to the login screen — that interruption is what makes a
            // long queue need babysitting. Guarded by CanReauthenticate, and attempted once
            // (sessionRenewed) so a genuinely dead password cannot spin here.
            if (result.SessionExpired && !sessionRenewed && _auth.CanReauthenticate)
            {
                sessionRenewed = true;

                ReportConnecting(attempt);

                if (await _auth.TryReauthenticateAsync(ct).ConfigureAwait(false))
                {
                    // Retry the same attempt number: the renewal is not the app's fault and
                    // should not consume one of its tries.
                    attempt--;
                    continue;
                }
            }

            // Auth, license, disk and "app not available" errors will not fix themselves.
            if (!transient || attempt == attempts) return result.WithResolvedAppStoreId(resolvedAppStoreId);

            // Back off briefly, then start over. Show the user that we are retrying
            // instead of leaving the bar frozen at wherever it died.
            ReportConnecting(attempt + 1);

            // Tick during the back-off too. A silent 2-6 s gap between attempts is
            // exactly when the user is most likely to think the app has hung.
            var backoffUntil = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(2 * attempt);
            while (DateTimeOffset.UtcNow < backoffUntil)
            {
                await Task.Delay(ReportInterval, ct).ConfigureAwait(false);
                ReportConnecting(attempt + 1);
            }
        }

        return DownloadResult.Fail(lastError ?? Loc.Get("L.Error.DownloadFailed"))
            .WithResolvedAppStoreId(resolvedAppStoreId);
    }

    /// <summary>
    /// Whether a failed download is worth retrying by bundle identifier.
    ///
    /// Limited to the "not in the store" verdict: any other error (wrong password, no
    /// licence, full disk, network) would fail the same way a second time, and re-running a
    /// multi-second Apple handshake for nothing is a delay the user feels.
    ///
    /// Note this is the weaker of the two ways to name an app, not a stronger fallback: it
    /// is worth trying only because a device can report an id that the store has since
    /// retired.
    /// </summary>
    private static bool ShouldRetryByBundleId(DownloadResult result, AppEntry app)
        => app.AppStoreId > 0
           && !string.IsNullOrWhiteSpace(app.BundleId)
           && !result.SessionExpired
           && !result.LicenseRequired
           && IsNotInStoreOutput(result.Detail);

    private enum ResolvedIdSource
    {
        None = 0,
        PurchaseHistory = 1,
        LocalCatalog = 2,
        GlobalStorefront = 3,
    }

    private static AppEntry CloneWithResolvedId(AppEntry source, long id, LicenseState? license = null) => new()
    {
        Name = source.Name,
        AppStoreId = id,
        BundleId = source.BundleId,
        IconUrl = source.IconUrl,
        IconUrlLarge = source.IconUrlLarge,
        CachedIconPath = source.CachedIconPath,
        Developer = source.Developer,
        LatestVersion = source.LatestVersion,
        Category = source.Category,
        FileSizeBytes = source.FileSizeBytes,
        MinimumOsVersion = source.MinimumOsVersion,
        License = license ?? source.License,
        IsProvisional = source.IsProvisional,
        HasLocalMetadata = source.HasLocalMetadata,
    };

    private async Task<AppEntry?> TryResolveFromColdPurchasesAsync(AppEntry app, CancellationToken ct)
    {
        try
        {
            var (purchases, email, ok) = await GetCachedFullPurchasesAsync(forceRefresh: false, ct)
                .ConfigureAwait(false);
            if (!ok || purchases.Count == 0)
                return null;

            if (HydratePurchasesLocalAsync is not null)
            {
                try { await HydratePurchasesLocalAsync(purchases, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    AppLog.Debug(() => $"download: local purchase hydration skipped: {ex.Message}");
                }
            }

            var match = CloudAppService.MatchPurchase(app.BundleId, app.Name, app.AppStoreId, purchases);
            if (match is not null && match.AppStoreId > 0)
            {
                AppLog.Info(
                    $"download: resolved '{app.Name}' ({app.BundleId}) -> AppStoreId {match.AppStoreId} " +
                    $"from purchase history ({email})");
                return CloneWithResolvedId(app, match.AppStoreId, LicenseState.Owned);
            }
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            AppLog.Debug(() => $"download: cold purchase ID resolution skipped for '{app.Name}': {ex.Message}");
        }

        return null;
    }

    /// <summary>
    /// Resolves a missing numeric <see cref="AppEntry.AppStoreId"/> so delisted cloud/device
    /// apps download via <c>ipatool download -i &lt;id&gt;</c> (identical to Direct Download)
    /// instead of failing with <c>-b &lt;bundleId&gt; -> app not found</c>.
    /// </summary>
    private async Task<(AppEntry Entry, ResolvedIdSource Source)> TryResolveMissingAppStoreIdAsync(
        AppEntry app,
        CancellationToken ct)
    {
        // 1. Fast zero-wait check against an already-warm purchase history cache (authoritative
        //    for the signed-in Apple ID, so it takes precedence over static catalog heuristics).
        if (_auth.IsAuthenticated
            && TryGetCachedFullPurchases(out var cachedPurchases, out var cachedEmail)
            && cachedPurchases.Count > 0)
        {
            if (HydratePurchasesLocalAsync is not null)
            {
                try { await HydratePurchasesLocalAsync(cachedPurchases, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    AppLog.Debug(() => $"download: local purchase hydration skipped: {ex.Message}");
                }
            }

            try
            {
                var cachedMatch = CloudAppService.MatchPurchase(app.BundleId, app.Name, app.AppStoreId, cachedPurchases);
                if (cachedMatch is not null && cachedMatch.AppStoreId > 0)
                {
                    AppLog.Info(
                        $"download: resolved '{app.Name}' ({app.BundleId}) -> AppStoreId {cachedMatch.AppStoreId} " +
                        $"from cached purchase history ({cachedEmail})");
                    return (CloneWithResolvedId(app, cachedMatch.AppStoreId, LicenseState.Owned),
                        ResolvedIdSource.PurchaseHistory);
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                AppLog.Debug(() => $"download: cached purchase match skipped for '{app.Name}': {ex.Message}");
            }
        }

        // 2. Check the local catalog / known bundle->ID table / unique name / distinctive
        //    bundle-ID tokens (0 ms, no network calls or Apple rate limits).
        try
        {
            if (LocalCatalogIdResolver?.Invoke(app.BundleId, app.Name) is { } localId && localId > 0)
            {
                AppLog.Info(
                    $"download: resolved '{app.Name}' ({app.BundleId}) -> AppStoreId {localId} " +
                    "from local catalog");
                return (CloneWithResolvedId(app, localId), ResolvedIdSource.LocalCatalog);
            }
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            AppLog.Debug(() => $"download: local catalog ID resolution skipped for '{app.Name}': {ex.Message}");
        }

        // 3. Fallback: look up BundleId across all global storefronts (e.g. US) for apps
        //    removed only from the regional storefront (like DJI Mimo in RU) without
        //    blocking on a full multi-year list-purchases scan.
        if (!string.IsNullOrWhiteSpace(app.BundleId))
        {
            foreach (var storefront in ItunesStorefront.Candidates)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    var url = $"https://itunes.apple.com/lookup?bundleId={Uri.EscapeDataString(app.BundleId!)}"
                              + ItunesStorefront.CountryParam(storefront);
                    using var response = await _http.GetAsync(url, ct).ConfigureAwait(false);
                    if (!response.IsSuccessStatusCode) continue;

                    await using var body = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                    using var doc = await JsonDocument.ParseAsync(body, cancellationToken: ct).ConfigureAwait(false);
                    if (!doc.RootElement.TryGetProperty("results", out var arr) || arr.ValueKind != JsonValueKind.Array)
                        continue;

                    foreach (var item in arr.EnumerateArray())
                    {
                        if (item.TryGetProperty("trackId", out var tid) && tid.ValueKind == JsonValueKind.Number)
                        {
                            var id = tid.GetInt64();
                            if (id > 0)
                            {
                                AppLog.Info(
                                    $"download: resolved '{app.Name}' ({app.BundleId}) -> AppStoreId {id} " +
                                    $"via global storefront '{(string.IsNullOrEmpty(storefront) ? "us" : storefront)}'");
                                return (CloneWithResolvedId(app, id), ResolvedIdSource.GlobalStorefront);
                            }
                        }
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch { /* try next storefront */ }
            }
        }

        // 4. Last resort: fetch the signed-in Apple ID's full purchase history (authoritative
        //    even for apps completely deleted from every App Store worldwide).
        if (_auth.IsAuthenticated && !TryGetCachedFullPurchases(out _, out _))
        {
            var purchased = await TryResolveFromColdPurchasesAsync(app, ct).ConfigureAwait(false);
            if (purchased is not null && purchased.AppStoreId > 0)
                return (purchased, ResolvedIdSource.PurchaseHistory);
        }

        return (app, ResolvedIdSource.None);
    }

    /// <summary>One ipatool download invocation. Returns the result plus whether the
    /// failure looks retryable.</summary>
    private async Task<(DownloadResult Result, bool Transient)> DownloadOnceAsync(
        AppEntry app,
        string outputPath,
        string stagingDir,
        bool autoPurchase,
        long[] sizeHint,
        IProgress<DownloadProgress>? progress,
        int attempt,
        CancellationToken ct,
        string? externalVersionId = null,
        bool cookieJarRetried = false,
        bool purchaseRetried = false)
    {
        var ipatoolTarget = NativePathHelper.ResolveSafeNativeOutputPath(outputPath, app.AppStoreId, out var stagedToMove);
        if (!string.Equals(ipatoolTarget, outputPath, StringComparison.OrdinalIgnoreCase))
        {
            AppLog.Info($"Path mapping: '{outputPath}' -> native '{ipatoolTarget}'" +
                        (stagedToMove is not null ? " (staged move)" : " (8.3 alias)"));
        }

        // A leftover file from a previous attempt would be read by the poller as
        // instant 100% at an absurd speed, so clear it (and any partials) first.
        TryDeleteStaleFiles(outputPath);
        if (stagedToMove is not null) TryDeleteStaleFiles(stagedToMove);
        if (!string.Equals(ipatoolTarget, outputPath, StringComparison.OrdinalIgnoreCase))
            TryDeleteStaleFiles(ipatoolTarget);
        TryCleanStaging(stagingDir);

        // The numeric store id is preferred: it names the exact app and still works for
        // apps Apple has pulled from every storefront. Only when the device gave no id at
        // all is the bundle identifier used instead - ipatool then resolves it through the
        // store, which is weaker (a delisted app is not found), but refusing outright would
        // block apps that are perfectly downloadable.
        var byBundleId = app.AppStoreId <= 0 && !string.IsNullOrWhiteSpace(app.BundleId);

        var args = new List<string>
        {
            "download",
        };
        if (byBundleId)
            // "-b" and nothing else: the bundled ipatool rejects --bundle-identifier and
            // answers with its usage text, which the caller then reports as a failed
            // download. Its own usage line spells the flag as "-b BUNDLE_ID".
            args.AddRange(new[] { "-b", app.BundleId! });
        else
            args.AddRange(new[] { "-i", app.AppStoreId.ToString() });

        args.AddRange(new[]
        {
            "-o", ipatoolTarget,
            "--keychain-passphrase", _auth.ActiveKeychainPassphrase,
        });
        if (autoPurchase) args.Add("--purchase");

        // Pins this attempt to a specific build, set only by the empty-songList self-heal
        // below. Never passed on the first attempt: pinning the very first request would
        // stop this from ever picking up an app update.
        if (!string.IsNullOrWhiteSpace(externalVersionId))
            args.AddRange(new[] { "--external-version-id", externalVersionId });

        // NOTE: "--format json" is deliberately NOT passed here.
        // In JSON mode ipatool suppresses the progress bar entirely and prints a single
        // summary line at the end, so there is nothing to parse while the download runs.
        // Text mode gives us percent, transferred/total bytes and speed in real time.

        // Redirect the child's temp directory onto the destination volume so its
        // final move is a rename, not a full-size cross-volume copy.
        var env = new Dictionary<string, string>(
            TransferTuning.BuildChildEnvironment(stagingDir),
            StringComparer.OrdinalIgnoreCase);
        if (_tools.IpatoolEnvironment is { } toolEnvironment)
            foreach (var (key, value) in toolEnvironment)
                env[key] = value;

        var state = new TransferState();
        var startedUtc = DateTimeOffset.UtcNow;
        state.Touch();

        // Diagnostics: the plain-text progress format is an ipatool implementation
        // detail that varies by version, so record a bounded sample of raw segments.
        // Without this, a format the regexes do not cover is invisible — the bar just
        // silently never moves. Capped so a chatty tool cannot flood the log.
        var loggedSegments = 0;
        var loggedNoTotal = 0;

        // ---- Parse each progress-bar frame / log line -------------------------------
        void OnSegment(string segment)
        {
            if (string.IsNullOrWhiteSpace(segment)) return;

            // Any output at all means the process is alive.
            state.TouchOutput();

            // "We understood this frame" and "the transfer actually advanced" are two
            // different things, and conflating them is what disabled the stall watchdog.
            // sawNumbers drives the diagnostics below; movedForward drives the watchdog.
            var sawNumbers = false;
            var movedForward = false;

            var pair = BytesPairRegex().Match(segment);
            if (pair.Success &&
                TryParseNumber(pair.Groups[1].Value, out var doneVal) &&
                TryParseNumber(pair.Groups[3].Value, out var totalVal))
            {
                var totalUnit = pair.Groups[4].Value;
                var doneUnit = pair.Groups[2].Success && pair.Groups[2].Value.Length > 0
                    ? pair.Groups[2].Value
                    : totalUnit;

                var done = ToBytes(doneVal, doneUnit);
                var total = ToBytes(totalVal, totalUnit);

                // The progress bar is the authoritative source for the total size —
                // the iTunes lookup value is for a generic device and can be off by
                // tens of percent after app thinning, which is what made the bar
                // stall at ~80% or slam into the 99% clamp.
                if (total > 0) Volatile.Write(ref sizeHint[0], total);
                if (done >= 0 && state.SetDownloaded(done)) movedForward = true;
                sawNumbers = true;
            }
            else
            {
                // No pair, so the bar is running without a known total. It still prints
                // the bytes transferred, and taking them is better than relying only on
                // the on-disk probe: ipatool downloads into its own .tmp and repackages
                // afterwards, so the file we poll can lag well behind the real transfer.
                var single = SingleBytesRegex().Match(segment);
                if (single.Success && TryParseNumber(single.Groups[1].Value, out var oneVal))
                {
                    var done = ToBytes(oneVal, single.Groups[2].Value);
                    if (done > 0)
                    {
                        if (state.SetDownloaded(done)) movedForward = true;
                        sawNumbers = true;
                    }
                }
            }

            var speed = SpeedRegex().Match(segment);
            if (speed.Success && TryParseNumber(speed.Groups[1].Value, out var speedVal))
            {
                // Note: a reported speed is NOT proof of life. A stalled ipatool keeps
                // printing its last frame, and "0 B/s" is the clearest evidence the
                // transfer is dead — it must never refresh the watchdog.
                state.ReportedSpeed = ToBytes(speedVal, speed.Groups[2].Value);
                sawNumbers = true;
            }

            var pct = PercentRegex().Match(segment);
            if (pct.Success)
            {
                var valStr = pct.Groups[1].Success && pct.Groups[1].Length > 0
                    ? pct.Groups[1].Value
                    : pct.Groups[2].Value;
                if (TryParseNumber(valStr, out var pctVal))
                {
                    if (state.AdvancePercent(Math.Clamp(pctVal, 0, 100))) movedForward = true;
                    sawNumbers = true;
                }
            }

            // Only real forward movement resets the stall timer.
            if (movedForward) state.Touch();

            if (sawNumbers)
            {

                // A segment we partly understood but which yielded no total is exactly
                // the case that leaves the user with "total unknown" — and it used to
                // be invisible here, because matching the speed alone marked the segment
                // as recognised and skipped the logging below. Sample a few of these so
                // the real bar format can be read off the log instead of guessed at.
                if (Volatile.Read(ref sizeHint[0]) <= 0 &&
                    loggedNoTotal < 5 && segment.Trim().Length > 1)
                {
                    loggedNoTotal++;
                    AppLog.Info($"ipatool|no-total| {segment.Trim()}");
                }
            }
            else if (loggedSegments < 40 && segment.Trim().Length > 1)
            {
                // A segment carrying no numbers we recognise. Logging these is what
                // makes an unsupported progress format diagnosable from a user's log
                // instead of guesswork.
                loggedSegments++;
                AppLog.Info($"ipatool| {segment.Trim()}");
            }
        }

        // ---- Single reporter loop: file polling + parsed values ----------------------
        using var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var watchdogFired = false;

        var reporter = Task.Run(async () =>
        {
            double emaSpeed = 0;
            long derivedTotal = 0;
            long prevBytes = 0;
            var prevTime = DateTimeOffset.UtcNow;
            var sawBytes = false;

            try
            {
                while (!attemptCts.IsCancellationRequested)
                {
                    await Task.Delay(ReportInterval, attemptCts.Token).ConfigureAwait(false);

                    var now = DateTimeOffset.UtcNow;

                    // On-disk size is the fallback when the tool prints no numbers.
                    var onDisk = Math.Max(
                        ProbeSize(outputPath, stagingDir, startedUtc.UtcDateTime, app.BundleId),
                        ProbeSize(ipatoolTarget, stagingDir, startedUtc.UtcDateTime, app.BundleId));
                    if (stagedToMove is not null)
                        onDisk = Math.Max(onDisk, ProbeSize(stagedToMove, stagingDir, startedUtc.UtcDateTime, app.BundleId));

                    var parsed = state.Downloaded;
                    var downloaded = Math.Max(onDisk, parsed);
                    var total = Volatile.Read(ref sizeHint[0]);

                    // A seeded total can be stale - the app was updated since the copy on
                    // disk, or since the size was last measured. Once the transfer passes
                    // it, keeping it would clamp the bar just short of the end for the rest
                    // of the download; an honest indeterminate bar is better than a fake
                    // one stuck at 99%.
                    if (total > 0 && downloaded > total * 1.02)
                    {
                        AppLog.Info($"size: dropping a stale total ({total / 1048576.0:F1}MB) " +
                                    $"passed by {downloaded / 1048576.0:F1}MB");
                        Volatile.Write(ref sizeHint[0], 0);
                        total = 0;
                    }

                    // If total is known (e.g. from app metadata/catalog or previously learned)
                    // but downloaded is not yet readable from disk/tool, synthesize downloaded
                    // from reported percent so the user sees both % and MB immediately.
                    if (total > 0 && downloaded <= 0 && state.ReportedPercent > 0)
                    {
                        downloaded = (long)(total * (state.ReportedPercent / 100.0));
                    }

                    // Still no total: derive one from the percentage the tool prints and the
                    // bytes we can see. This is the case for apps Apple has delisted - the
                    // catalog has no entry to look up and the transfer carries no
                    // Content-Length - so without this the bar stays indeterminate for the
                    // whole download and the size is never shown at all.
                    //
                    // Deliberately computed against the on-disk size rather than ipatool's
                    // own byte count: the tool does not always print bytes next to the
                    // percentage, and the file it is writing into is always measurable.
                    // Recomputed every tick because a rounded percentage is coarse early on
                    // (at 5% it can be out by a tenth) and sharpens as the download runs;
                    // kept in a local so it is never mistaken for a measured size, learned,
                    // or remembered across runs.
                    if (total <= 0 && downloaded > 0 && state.ReportedPercent >= 1)
                    {
                        var derived = (long)(downloaded / (state.ReportedPercent / 100.0));
                        if (derived > downloaded)
                        {
                            if (derivedTotal <= 0)
                                AppLog.Info(
                                    $"size: no catalog entry and no Content-Length; deriving " +
                                    $"the total from {state.ReportedPercent:F0}% of " +
                                    $"{downloaded / 1048576.0:F1}MB -> {derived / 1048576.0:F1}MB");
                            derivedTotal = derived;
                            Volatile.Write(ref sizeHint[0], derived);
                        }
                    }
                    if (total <= 0) total = derivedTotal;

                    // If total was derived and downloaded is still 0 (e.g. disk buffering),
                    // calculate downloaded from total and percentage.
                    if (total > 0 && downloaded <= 0 && state.ReportedPercent > 0)
                    {
                        downloaded = (long)(total * (state.ReportedPercent / 100.0));
                    }

                    if (downloaded > 0 || state.ReportedPercent > 0)
                    {
                        if (!sawBytes)
                        {
                            // First real byte reading: baseline the speed window here so
                            // we never divide a large initial size by a tiny elapsed and
                            // report a nonsense speed on the first tick.
                            sawBytes = true;
                            prevBytes = downloaded;
                            prevTime = now;

                            // Which source actually produced the first bytes, and how
                            // long it took to leave the Connecting phase.
                            AppLog.Info(
                                $"progress: first progress after {(now - startedUtc).TotalSeconds:F1}s " +
                                $"(disk={onDisk / 1048576.0:F1}MB parsed={parsed / 1048576.0:F1}MB " +
                                $"pct={state.ReportedPercent:F1}% total={total / 1048576.0:F1}MB)");
                        }
                        if (downloaded > prevBytes || state.ReportedPercent > 0) state.Touch();
                    }

                    // Speed: prefer the tool's own figure, else a smoothed local estimate.
                    // EMA (not a hard window reset) so a single locked read doesn't make
                    // the number jump to zero and back.
                    var elapsedSince = (now - prevTime).TotalSeconds;
                    if (elapsedSince >= 0.4)
                    {
                        var instant = downloaded > prevBytes ? (downloaded - prevBytes) / elapsedSince : 0;
                        emaSpeed = emaSpeed <= 0 ? instant : emaSpeed * 0.7 + instant * 0.3;
                        prevBytes = downloaded;
                        prevTime = now;
                    }
                    var speed = state.ReportedSpeed > 0 ? state.ReportedSpeed : emaSpeed;

                    // Percent: byte ratio when the total is known, else the tool's own
                    // percent, else 0 (UI shows an indeterminate bar — never a fake value).
                    double percent;
                    if (state.ReportedPercent > 0)
                    {
                        var bytePercent = total > 0 && downloaded > 0
                            ? Math.Clamp(downloaded / (double)total * 100.0, 0, 99.5)
                            : 0;
                        percent = Math.Clamp(Math.Max(state.ReportedPercent, bytePercent), 0, 99.5);
                    }
                    else if (total > 0 && downloaded > 0)
                    {
                        percent = Math.Clamp(downloaded / (double)total * 100.0, 0, 99.5);
                    }
                    else
                    {
                        percent = 0;
                    }

                    var idleFor = now - state.LastActivity;

                    DownloadPhase phase;
                    if (downloaded <= 0 && state.ReportedPercent <= 0)
                    {
                        phase = DownloadPhase.Connecting;
                    }
                    else if (total > 0 && downloaded >= total * 0.98 && idleFor.TotalSeconds > 1.5)
                    {
                        phase = DownloadPhase.Finalizing;
                    }
                    else if (state.ReportedPercent >= 99.5 && idleFor.TotalSeconds > 1.5)
                    {
                        phase = DownloadPhase.Finalizing;
                    }
                    else if (total <= 0 && downloaded > 0 && idleFor.TotalSeconds > 4.0)
                    {
                        // Unknown total and the bytes stopped: most likely repackaging.
                        phase = DownloadPhase.Finalizing;
                    }
                    else
                    {
                        phase = DownloadPhase.Transferring;
                    }

                    progress?.Report(new DownloadProgress(
                        phase == DownloadPhase.Finalizing ? Math.Max(percent, 99) : percent,
                        downloaded,
                        total,
                        phase == DownloadPhase.Finalizing ? 0 : speed,
                        phase,
                        now - startedUtc,
                        attempt));

                    // ---- Watchdog: a dead socket must not hang the queue forever ----
                    var limit = phase switch
                    {
                        DownloadPhase.Connecting => ConnectTimeout,
                        // Repackaging a large IPA is legitimately slow and silent.
                        DownloadPhase.Finalizing => TimeSpan.FromMinutes(10),
                        _ => StallTimeout,
                    };

                    // While connecting, any output counts as proof of life: the
                    // handshake produces no byte counts, so judging it by bytes alone
                    // would kill a download that is simply slow to start.
                    var silentFor = phase == DownloadPhase.Connecting
                        ? now - state.LastOutput
                        : idleFor;

                    if (silentFor > limit)
                    {
                        // Say why out loud. A stall that is retried silently looks to the
                        // user exactly like the hang this watchdog exists to prevent.
                        AppLog.Warn(
                            $"watchdog: no progress for {silentFor.TotalSeconds:F0}s " +
                            $"(limit {limit.TotalSeconds:F0}s, phase {phase}, " +
                            $"attempt {attempt}, {downloaded / 1048576.0:F1}MB" +
                            (total > 0 ? $"/{total / 1048576.0:F1}MB" : "") +
                            ") - restarting the transfer");

                        watchdogFired = true;
                        try { attemptCts.Cancel(); } catch { }
                        return;
                    }
                }
            }
            catch (OperationCanceledException) { /* normal shutdown */ }
        });

        ProcessResult result;
        try
        {
            IpatoolProfile.RepairCookieJar(_tools);

            result = await _runner.RunStreamingAsync(
                _tools.IpatoolPath,
                args,
                onSegment: OnSegment,
                environment: env.Count > 0 ? env : null,
                workingDirectory: _tools.IpatoolWorkingDirectory,
                closeStdin: true,
                ct: attemptCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Distinguish "user pressed cancel" (rethrow) from "the watchdog killed a
            // dead socket" (retryable).
            ct.ThrowIfCancellationRequested();

            TryDeleteStaleFiles(outputPath);
            if (stagedToMove is not null) TryDeleteStaleFiles(stagedToMove);
            if (!string.Equals(ipatoolTarget, outputPath, StringComparison.OrdinalIgnoreCase))
                TryDeleteStaleFiles(ipatoolTarget);
            return (DownloadResult.Fail(Loc.Get("L.Error.ConnectionStalled")), true);
        }
        finally
        {
            attemptCts.Cancel();
            try { await reporter.ConfigureAwait(false); } catch { /* reporter shutdown */ }
        }

        if (watchdogFired)
        {
            TryDeleteStaleFiles(outputPath);
            if (stagedToMove is not null) TryDeleteStaleFiles(stagedToMove);
            if (!string.Equals(ipatoolTarget, outputPath, StringComparison.OrdinalIgnoreCase))
                TryDeleteStaleFiles(ipatoolTarget);
            return (DownloadResult.Fail(Loc.Get("L.Error.ConnectionStalled")), true);
        }

        var output = result.CombinedOutput;

        // Move staged file to desired output path if staging was required
        if (result.Success && stagedToMove is not null && File.Exists(stagedToMove))
        {
            try
            {
                if (File.Exists(outputPath)) File.Delete(outputPath);
                File.Move(stagedToMove, outputPath);
            }
            catch (Exception ex)
            {
                AppLog.Warn($"Could not move staged download to \"{outputPath}\" ({ex.Message}); copying instead.");
                try
                {
                    File.Copy(stagedToMove, outputPath, overwrite: true);
                    File.Delete(stagedToMove);
                }
                catch (Exception copyEx)
                {
                    AppLog.Warn($"Copy also failed: {copyEx.Message}");
                }
            }
        }

        // ---- Success ---------------------------------------------------------------
        var finalPath = File.Exists(outputPath)
            ? outputPath
            : (File.Exists(ipatoolTarget) ? ipatoolTarget : ResolveOutputPath(output, outputPath));
        if (result.Success && finalPath is not null && File.Exists(finalPath))
        {
            var finalTotal = new FileInfo(finalPath).Length;
            if (finalTotal > 0)
            {
                Volatile.Write(ref sizeHint[0], finalTotal);
                app.FileSizeBytes = finalTotal;

                // Remember the measured size on disk. For delisted apps this is the only
                // way to ever learn it: they are absent from Apple's catalog, and Apple
                // sends no Content-Length for them either, so the first download can only
                // show bytes-so-far. Recording it now means the next one has a real total
                // and a bar that fills.
                RememberSize(app, finalTotal);
            }
            progress?.Report(new DownloadProgress(
                100, finalTotal, finalTotal, 0, DownloadPhase.Transferring, DateTimeOffset.UtcNow - startedUtc, attempt));
            TryCleanStaging(stagingDir);

            // The repackaging step that puts the FairPlay licence into the archive belongs to
            // ipatool, and a download that exits 0 without it is indistinguishable from a good
            // one by size or exit code alone. Record what actually landed on disk: an archive
            // missing its licence installs cleanly and then will not launch, and this log line
            // is what tells that apart from a device fault later on.
            var license = IpaLicense.Inspect(finalPath);
            if (license.IsDefinitelyUnlicensed)
                AppLog.Warn($"Downloaded {app.Name} WITHOUT a FairPlay licence — " +
                            $"it will install but not launch: {license.Describe()}");
            else if (license.IsPartiallyLicensed)
                AppLog.Warn($"Downloaded {app.Name} without the blob its manifest names for " +
                            $"the main binary: {license.Describe()}");
            else
                AppLog.Info($"Licence check for {app.Name}: {license.Describe()}");

            return (DownloadResult.Ok(finalPath), false);
        }

        // ---- Failure classification -------------------------------------------------
        if (AuthService.IsStoreSessionExpiredError(output))
        {
            AppLog.Warn($"Download {app.Name}: {SessionExpiredDetail}");
            return (DownloadResult.Expired(output), false);
        }

        if (!cookieJarRetried && IpatoolProfile.IsCookieJarFailure(output))
        {
            AppLog.Warn($"Download {app.Name}: cookie jar failure detected; resetting cookies and retrying once.");
            IpatoolProfile.RepairCookieJar(_tools, force: true);
            return await DownloadOnceAsync(
                app, outputPath, stagingDir, autoPurchase, sizeHint, progress, attempt, ct,
                externalVersionId: externalVersionId,
                cookieJarRetried: true,
                purchaseRetried: purchaseRetried).ConfigureAwait(false);
        }

        var error = ExtractError(output);
        AppLog.Warn($"Download {app.Name} failed: {error}");

        // When automatic licensing is enabled, attempt to acquire or validate the Apple ID license
        // through buyProduct (with Store AMD proof) and retry the download before giving up.
        var isLicenseRequired = LicenseRequiredRegex().IsMatch(output);
        var isEmptySongList = output.Contains("empty songlist", StringComparison.OrdinalIgnoreCase)
            || output.Contains("failuretype 5002", StringComparison.OrdinalIgnoreCase);
        var hasTargetId = app.AppStoreId > 0 || !string.IsNullOrWhiteSpace(app.BundleId);

        // An empty songList can be caused by stale/poisoned cookies in ~/.ipatool.
        // Force-reset the jar once and retry when a jar file actually existed on disk.
        if (isEmptySongList && !cookieJarRetried && !purchaseRetried && IpatoolProfile.RepairCookieJar(_tools, force: true))
        {
            AppLog.Info($"download: {app.Name} got an empty songList; reset cookie jar and retrying once");
            return await DownloadOnceAsync(
                app, outputPath, stagingDir, autoPurchase, sizeHint, progress, attempt, ct,
                externalVersionId: externalVersionId,
                cookieJarRetried: true,
                purchaseRetried: false).ConfigureAwait(false);
        }

        string? purchaseFailureError = null;
        if ((isLicenseRequired || isEmptySongList) && autoPurchase && !purchaseRetried && hasTargetId)
        {
            AppLog.Info($"download: {app.Name} requires license/session validation; acquiring via purchase...");
            var (purchased, purchaseError, sessionExpired) = await PurchaseAsync(app.AppStoreId, app.BundleId, ct).ConfigureAwait(false);
            if (purchased)
            {
                AppLog.Info($"download: license/session verified for {app.Name}; retrying download");
                var (purchasedRetry, retryTransient) = await DownloadOnceAsync(
                    app, outputPath, stagingDir, false, sizeHint, progress, attempt, ct,
                    externalVersionId: externalVersionId,
                    cookieJarRetried: cookieJarRetried,
                    purchaseRetried: true).ConfigureAwait(false);
                if (purchasedRetry.Success || purchasedRetry.SessionExpired)
                    return (purchasedRetry, false);

                if (!string.IsNullOrWhiteSpace(purchasedRetry.Error))
                    return (purchasedRetry, retryTransient);
            }
            else if (sessionExpired)
            {
                return (DownloadResult.Expired(output), false);
            }
            else
            {
                purchaseFailureError = purchaseError;
            }
        }

        if (isLicenseRequired)
        {
            if (!string.IsNullOrWhiteSpace(purchaseFailureError)
                && purchaseFailureError != Loc.Get("L.Error.NotPurchased"))
            {
                return (DownloadResult.Fail(purchaseFailureError, error), false);
            }
            return (DownloadResult.NeedsLicense(error), false);
        }

        var isTransient = TransientRegex().IsMatch(output);
        if (isTransient)
        {
            TryDeleteStaleFiles(outputPath);
            if (stagedToMove is not null) TryDeleteStaleFiles(stagedToMove);
            if (!string.Equals(ipatoolTarget, outputPath, StringComparison.OrdinalIgnoreCase))
                TryDeleteStaleFiles(ipatoolTarget);
        }

        // Apple sometimes refuses an *unpinned* redownload of an app the account already
        // owns with an empty "songList" (ipatool surfaces this as "unexpected response:
        // empty songList", also seen as FailureType 5002). Apple often accepts the very same
        // redownload once it is pinned to a specific external version id, so resolving one
        // via ListVersionsWithStatusAsync and retrying once, pinned, turns that dead end
        // into a working download.
        if (isEmptySongList && externalVersionId is null && app.AppStoreId > 0)
        {
            AppLog.Info($"download: {app.Name} got an empty songList on an unpinned redownload; " +
                        "resolving the current external version id and retrying pinned to it");

            string? pinnedVersionId = null;
            var versionsSessionExpired = false;
            string? versionsErrorDetail = null;
            try
            {
                var versionsResult = await ListVersionsWithStatusAsync(app.AppStoreId, ct).ConfigureAwait(false);
                if (versionsResult.SessionExpired)
                {
                    versionsSessionExpired = true;
                    versionsErrorDetail = versionsResult.Detail;
                }
                else
                {
                    pinnedVersionId = versionsResult.Versions.FirstOrDefault();
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                AppLog.Warn($"download: could not resolve an external version id for {app.Name}: {ex.Message}");
            }

            if (versionsSessionExpired)
            {
                AppLog.Warn($"download: list-versions reported expired session for {app.Name}: {versionsErrorDetail}");
                return (DownloadResult.Expired(versionsErrorDetail ?? output), false);
            }

            if (string.IsNullOrWhiteSpace(pinnedVersionId))
            {
                try { pinnedVersionId = await ResolveExternalVersionIdAsync(app.AppStoreId, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception ex) { AppLog.Warn($"catalog lookup failed for {app.Name}: {ex.Message}"); }
            }

            if (!string.IsNullOrWhiteSpace(pinnedVersionId))
            {
                var (pinnedResult, pinnedTransient) = await DownloadOnceAsync(
                    app, outputPath, stagingDir,
                    autoPurchase: false,
                    sizeHint, progress, attempt, ct,
                    externalVersionId: pinnedVersionId,
                    cookieJarRetried: cookieJarRetried,
                    purchaseRetried: true).ConfigureAwait(false);

                if (pinnedResult.Success || pinnedResult.SessionExpired)
                    return (pinnedResult, false);

                // If the pinned retry just hit the same generic NotPurchased/DownloadFailed
                // verdict while the outer purchase returned a more specific reason (e.g. 503
                // StoreUnavailable or NotInStore for a delisted app), keep the outer reason.
                if (!string.IsNullOrWhiteSpace(purchaseFailureError)
                    && purchaseFailureError != Loc.Get("L.Error.DownloadFailed")
                    && (pinnedResult.Error == Loc.Get("L.Error.NotPurchased")
                        || pinnedResult.Error == Loc.Get("L.Error.DownloadFailed"))
                    && (purchaseFailureError != Loc.Get("L.Error.NotPurchased") || app.License != LicenseState.Owned))
                {
                    return (DownloadResult.Fail(purchaseFailureError, pinnedResult.Detail ?? error), pinnedTransient);
                }

                return (pinnedResult, pinnedTransient);
            }

        }

        var described = DescribeStoreFailure(output, app.License);
        if (!string.IsNullOrWhiteSpace(purchaseFailureError)
            && purchaseFailureError != Loc.Get("L.Error.DownloadFailed")
            && (isEmptySongList || described == Loc.Get("L.Error.DownloadFailed")))
        {
            if (purchaseFailureError != Loc.Get("L.Error.NotPurchased") || app.License != LicenseState.Owned)
                described = purchaseFailureError;
        }
        return (DownloadResult.Fail(described, error), isTransient);
    }

    /// <summary>
    /// Mutable per-attempt transfer state shared by the output parser (tool thread)
    /// and the reporter loop.
    ///
    /// Note: C# does not permit <c>volatile double</c>, so the speed and percent are
    /// stored as integers (speed in bytes/sec, percent scaled by 100) and exposed as
    /// doubles.
    /// </summary>
    private sealed class TransferState
    {
        private long _downloaded;
        private long _lastActivityTicks = DateTime.UtcNow.Ticks;
        private long _lastOutputTicks = DateTime.UtcNow.Ticks;
        private long _speedBps;
        private int _percentX100;

        /// <summary>Bytes reported by the tool's own progress bar.</summary>
        public long Downloaded => Volatile.Read(ref _downloaded);

        /// <summary>Speed reported by the tool, bytes/sec. 0 when unknown.</summary>
        public double ReportedSpeed
        {
            get => Volatile.Read(ref _speedBps);
            set => Volatile.Write(ref _speedBps, (long)Math.Max(0, value));
        }

        /// <summary>
        /// Percent reported by the tool, 0-100. 0 when unknown. Read-only by design:
        /// it advances through <see cref="AdvancePercent"/> so a repainted frame can
        /// neither walk it backwards nor be mistaken for progress.
        /// </summary>
        public double ReportedPercent => Volatile.Read(ref _percentX100) / 100.0;

        public DateTimeOffset LastActivity =>
            new(Volatile.Read(ref _lastActivityTicks), TimeSpan.Zero);

        /// <summary>
        /// Last moment the tool emitted anything at all, numeric or not. Used as
        /// proof-of-life while connecting: a handshake can be slow and completely
        /// silent on numbers, and killing it then is wrong.
        /// </summary>
        public DateTimeOffset LastOutput =>
            new(Volatile.Read(ref _lastOutputTicks), TimeSpan.Zero);

        public void TouchOutput() =>
            Volatile.Write(ref _lastOutputTicks, DateTime.UtcNow.Ticks);

        /// <summary>
        /// Records the byte count reported by the tool. Returns true only when the
        /// number actually moved forward.
        ///
        /// The return value is what the stall watchdog is judged on, and that is the
        /// whole point: ipatool keeps repainting "63.7% ... 0 B/s" long after the
        /// socket is dead. Treating a repaint as progress refreshed LastActivity on
        /// every frame, so the timeout never elapsed and the transfer hung forever
        /// instead of being retried.
        /// </summary>
        public bool SetDownloaded(long value)
        {
            // Monotonic: a re-rendered bar frame must never walk the number backwards.
            if (value > Volatile.Read(ref _downloaded))
            {
                Volatile.Write(ref _downloaded, value);
                return true;
            }
            return false;
        }

        /// <summary>
        /// Records the tool's own percentage, returning true only on a real increase.
        /// Fallback proof-of-progress for the bar format that prints a percentage but
        /// no byte totals.
        /// </summary>
        public bool AdvancePercent(double value)
        {
            var scaled = (int)Math.Clamp(value * 100, 0, 10000);
            if (scaled > Volatile.Read(ref _percentX100))
            {
                Volatile.Write(ref _percentX100, scaled);
                return true;
            }
            return false;
        }

        public void Touch() => Volatile.Write(ref _lastActivityTicks, DateTime.UtcNow.Ticks);
    }

    /// <summary>
    /// Builds the strictly ASCII output path.
    ///
    /// The path is handed to native tools (ipatool v3 is Go + C++ nlohmann/json +
    /// libzip). Non-ASCII bytes break them: nlohmann json.dump() throws
    /// "invalid UTF-8 byte" (type_error.316) and libzip zip_open fails with ENOENT
    /// on the mangled name.
    /// </summary>
    private string BuildOutputPath(AppEntry app, string? targetFolder = null, string? fileNameOverride = null)
    {
        // A user-supplied name (the direct-download screen's rename panel) always wins;
        // TryNormalizeIpaFileName is what guarantees it is ASCII-safe and ".ipa"-suffixed
        // before it ever reaches here, so it can be trusted as-is.
        var fileName = string.IsNullOrWhiteSpace(fileNameOverride)
            ? BuildDefaultFileName(app) + ".ipa"
            : fileNameOverride!;

        return Path.Combine(
            string.IsNullOrWhiteSpace(targetFolder) ? _tools.AppsFolder : targetFolder!,
            fileName);
    }

    /// <summary>
    /// Sanitizes an input string so that it can be safely used as a filename on the filesystem,
    /// preserving Unicode (such as Cyrillic, Greek, accented characters) while replacing characters
    /// invalid for NTFS / FAT32 / APFS (\ / : * ? " < > | and control chars) with underscores.
    /// </summary>
    public static string MakeValidFileName(string input)
    {
        if (string.IsNullOrWhiteSpace(input)) return "";

        var invalid = Path.GetInvalidFileNameChars();
        var sb = new System.Text.StringBuilder(input.Length);
        foreach (var ch in input)
        {
            if (Array.IndexOf(invalid, ch) >= 0 || ch is '<' or '>' or ':' or '"' or '/' or '\\' or '|' or '?' or '*' || ch < 32)
            {
                sb.Append('_');
            }
            else
            {
                sb.Append(ch);
            }
        }

        var collapsed = Regex.Replace(sb.ToString(), "_+", "_");
        return collapsed.Trim('_', ' ', '.');
    }

    /// <summary>
    /// The auto-generated output name (without extension) for <paramref name="app"/>:
    /// "Name_AppID_Version". Exposed so the direct-download screen can show and let the
    /// user edit the same name <see cref="BuildOutputPath"/> would otherwise pick silently.
    /// </summary>
    public static string BuildDefaultFileName(AppEntry app)
    {
        var safeName = MakeValidFileName(app.Name);
        if (string.IsNullOrEmpty(safeName))
            safeName = MakeValidFileName(app.BundleId ?? "");
        if (string.IsNullOrEmpty(safeName))
            safeName = "app";

        // No known version -> stamp the download date instead of a constant.
        var version = MakeValidFileName(app.LatestVersion ?? "");
        if (string.IsNullOrEmpty(version))
            version = DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        // Apps resolved by bundle identifier have no store id, and a literal "0" in the
        // name would make every one of them look like the same app. The bundle id is the
        // only identifier they do have, so it stands in.
        var identifier = app.AppStoreId > 0
            ? app.AppStoreId.ToString(CultureInfo.InvariantCulture)
            : MakeValidFileName(app.BundleId ?? "app");

        return $"{safeName}_{identifier}_{version}";
    }

    /// <summary>
    /// Validates and cleans a user-typed output file name for the direct-download rename
    /// panel. Strips a trailing ".ipa" the user may have typed (it is re-added by the
    /// caller), preserving Unicode letters (e.g. Cyrillic) while stripping filesystem-illegal
    /// characters. Fails only when nothing usable remains.
    /// </summary>
    public static bool TryNormalizeIpaFileName(string input, out string normalized)
    {
        var trimmed = input.Trim();
        if (trimmed.EndsWith(".ipa", StringComparison.OrdinalIgnoreCase))
            trimmed = trimmed[..^4];

        normalized = MakeValidFileName(trimmed);
        return !string.IsNullOrEmpty(normalized);
    }

    /// <summary>
    /// Adds " (2)", " (3)", … before the extension until the path is free, so a new
    /// download can land beside an existing file instead of on top of it.
    /// </summary>
    private static string MakeUniquePath(string path)
    {
        var dir = Path.GetDirectoryName(path) ?? "";
        var name = Path.GetFileNameWithoutExtension(path);
        var ext = Path.GetExtension(path);

        // Bounded so a pathological directory can never spin forever; 999 collisions
        // of one app is far past anything real.
        for (var i = 2; i < 1000; i++)
        {
            var candidate = Path.Combine(dir, $"{name} ({i}){ext}");
            if (!File.Exists(candidate)) return candidate;
        }

        // Last resort: a timestamp is effectively collision-free.
        return Path.Combine(
            dir,
            $"{name} ({DateTime.Now:yyyyMMdd-HHmmss}){ext}");
    }

    /// <summary>
    /// Asks the UI what to do about an existing file, honouring a previous
    /// "apply to all" answer. Falls back to KeepBoth when no resolver is attached or
    /// the prompt throws, because that is the only outcome that cannot lose data.
    /// </summary>
    private async Task<FileConflictDecision> ResolveConflictAsync(
        AppEntry app, string existingPath, CancellationToken ct)
    {
        if (_stickyConflictDecision is { } sticky) return sticky;

        var resolver = FileConflictResolver;
        if (resolver is null) return FileConflictDecision.KeepBoth;

        try
        {
            var info = new FileInfo(existingPath);
            var request = new FileConflictRequest(
                app.Name,
                existingPath,
                info.Exists ? info.Length : 0,
                info.Exists ? info.LastWriteTime : DateTime.Now);

            var response = await resolver(request, ct).ConfigureAwait(false);
            if (response.ApplyToAll) _stickyConflictDecision = response.Decision;
            return response.Decision;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            AppLog.Warn($"File conflict dialog failed ({ex.Message}); keeping both files.");
            return FileConflictDecision.KeepBoth;
        }
    }

    /// <summary>
    /// Completes a "replace" decision: the freshly downloaded file takes the place of
    /// the old one. Runs only after a successful transfer.
    ///
    /// If the swap itself fails (file locked by another program, for instance) the new
    /// download is kept under its temporary name and reported as the result — the user
    /// still has a working file rather than an error.
    /// </summary>
    private static DownloadResult FinishReplace(DownloadResult result, string? replaceTarget)
    {
        if (replaceTarget is null || result.IpaPath is null) return result;

        try
        {
            File.Delete(replaceTarget);
            File.Move(result.IpaPath, replaceTarget);
            return DownloadResult.Ok(replaceTarget);
        }
        catch (Exception ex)
        {
            AppLog.Warn(
                $"Could not replace \"{Path.GetFileName(replaceTarget)}\" ({ex.Message}); " +
                $"the new file was kept as \"{Path.GetFileName(result.IpaPath)}\".");
            return result;
        }
    }

    /// <summary>
    /// Live size of a file that another process is currently writing.
    ///
    /// This must NOT use <see cref="FileInfo.Length"/>. On NTFS the size held in the
    /// directory entry is only refreshed when the writer flushes or closes the handle,
    /// so <c>FileInfo.Length</c> — and the <c>FileInfo</c> objects returned by
    /// <c>EnumerateFiles</c>, which are populated from that same cached directory
    /// data — reports a stale value. In practice that means 0 for the entire duration
    /// of the download, then the full size the instant ipatool closes the file.
    ///
    /// That stale read is precisely why the bar sat on "Connecting to the App Store" and
    /// then jumped straight to finished. Opening a handle and querying the file object
    /// itself returns the true current length.
    ///
    /// <see cref="FileShare.ReadWrite"/> is required or the open fails while ipatool
    /// holds the file; <see cref="FileShare.Delete"/> is required so we never block
    /// the writer from renaming or removing it on completion.
    /// </summary>
    private static long LiveLength(string path)
    {
        try
        {
            using var fs = new FileStream(
                path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            return fs.Length;
        }
        catch
        {
            // Missing, renamed on completion, or briefly unopenable — try next tick.
            return 0;
        }
    }

    /// <summary>Extensions and names a partially downloaded IPA may carry.</summary>
    private static bool LooksLikePayload(string name) =>
        name.EndsWith(".ipa", StringComparison.OrdinalIgnoreCase)
        || name.EndsWith(".part", StringComparison.OrdinalIgnoreCase)
        || name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)
        || name.EndsWith(".download", StringComparison.OrdinalIgnoreCase)
        || name.Contains(".ipa.", StringComparison.OrdinalIgnoreCase)
        || name.StartsWith("ipatool", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Largest plausible in-flight size for this download.
    ///
    /// The temp filename and its location are an ipatool implementation detail that
    /// differs between v2 and v3, so this deliberately assumes neither: it checks the
    /// requested target, any freshly created candidate beside it, and everything in
    /// our staging folder. Staging is isolated per app/attempt so whatever is there
    /// necessarily belongs to the current download.
    /// </summary>
    private static long ProbeSize(string outputPath, string stagingDir, DateTime startedUtc, string? bundleId = null)
    {
        var best = Math.Max(LiveLength(outputPath), LiveLength(outputPath + ".tmp"));
        var dotPart = LiveLength(outputPath + ".part");
        if (dotPart > best) best = dotPart;

        // Destination folder candidates: strictly match on this app's target base name or bundle id
        // so concurrent downloads in the same directory never cross-pollinate sizes.
        var dir = Path.GetDirectoryName(outputPath);
        if (dir is not null && Directory.Exists(dir))
        {
            try
            {
                var baseName = Path.GetFileNameWithoutExtension(outputPath);
                foreach (var f in new DirectoryInfo(dir).EnumerateFiles("*", SearchOption.TopDirectoryOnly))
                {
                    if (!LooksLikePayload(f.Name)) continue;

                    var isDirectCandidate = (!string.IsNullOrEmpty(baseName) &&
                        f.Name.StartsWith(baseName, StringComparison.OrdinalIgnoreCase))
                        || (!string.IsNullOrEmpty(bundleId) &&
                        f.Name.StartsWith(bundleId, StringComparison.OrdinalIgnoreCase));

                    if (!isDirectCandidate) continue;

                    var len = LiveLength(f.FullName);
                    if (len > best) best = len;
                }
            }
            catch { /* enumeration raced with a rename; next tick */ }
        }

        // Staging folder: isolated per download, so no foreign files exist here.
        if (Directory.Exists(stagingDir))
        {
            try
            {
                foreach (var f in Directory.EnumerateFiles(stagingDir, "*", SearchOption.AllDirectories))
                {
                    var len = LiveLength(f);
                    if (len > best) best = len;
                }
            }
            catch { }
        }

        return best;
    }

    // ---- Learned sizes ---------------------------------------------------------------
    //
    // Apple's catalog answers nothing for delisted apps, and their downloads carry no
    // Content-Length, so neither the lookup below nor ipatool's progress bar can supply a
    // total. The size measured after a successful download is stored here and reused,
    // which is what lets the bar fill on the second and later runs.

    private static readonly object LearnedSizesLock = new();

    // String keys, because an app is remembered both as "<id>" and as "<id>@<version>": the
    // size changes with every release, and a figure left over from an older build made the
    // bar run past its own total. JSON object keys are strings anyway, so tables written by
    // earlier versions (which were keyed by the numeric id) still load unchanged.
    // Keyed by LearnedSizesFile path so separate DataFolderOverride instances (e.g. tests)
    // never read or poison another profile's learned sizes.
    private static readonly Dictionary<string, Dictionary<string, long>> LearnedSizesByPath =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Loads the learned-size table, or an empty one if absent/unreadable.</summary>
    private Dictionary<string, long> LoadLearnedSizes()
    {
        lock (LearnedSizesLock)
        {
            var path = _tools.LearnedSizesFile;
            if (LearnedSizesByPath.TryGetValue(path, out var existing))
                return existing;

            Dictionary<string, long> table;
            try
            {
                if (File.Exists(path))
                {
                    var json = File.ReadAllText(path);
                    table = JsonSerializer.Deserialize<Dictionary<string, long>>(json)
                            ?? new Dictionary<string, long>();
                }
                else
                {
                    table = new Dictionary<string, long>();
                }
            }
            catch
            {
                // A corrupt file must not break downloading; start over with an empty table.
                table = new Dictionary<string, long>();
            }

            LearnedSizesByPath[path] = table;
            return table;
        }
    }

    /// <summary>Records the exact size of a completed download for future runs.</summary>
    private void RememberSize(AppEntry app, long bytes)
    {
        var identity = LearnedIdentity(app);
        if (identity is null || bytes <= 0) return;

        try
        {
            lock (LearnedSizesLock)
            {
                var table = LoadLearnedSizes();
                var keys = LearnedKeys(identity, app.LatestVersion);

                // Both keys are written: the exact one so a re-download of this build gets
                // the right total, and the bare id so a build we have never seen still
                // starts from something close instead of nothing.
                var changed = false;
                foreach (var key in keys)
                {
                    if (table.TryGetValue(key, out var existing) && existing == bytes) continue;
                    table[key] = bytes;
                    changed = true;
                }
                if (!changed) return;

                Directory.CreateDirectory(_tools.DataFolder);
                File.WriteAllText(_tools.LearnedSizesFile, JsonSerializer.Serialize(table));
            }
        }
        catch
        {
            // Purely an optimisation: failing to persist costs an unknown total next time,
            // nothing more, so it must never surface as a download error.
        }
    }

    /// <summary>
    /// What a learned size is filed under, or null when the app cannot be identified.
    ///
    /// The store id is preferred so the table stays compatible with what earlier versions
    /// wrote, but a bundle identifier is accepted in its place. That second form is the
    /// whole point of this method: repacked and delisted entries ("… (Оригинал)") carry no
    /// store id, so keying on the id alone meant their size was never recorded and every
    /// download of them started over with no total - which is exactly the "всего неизвестно"
    /// the user still saw. Prefixed so a bundle identifier can never collide with an id.
    /// </summary>
    private static string? LearnedIdentity(AppEntry app)
    {
        if (app.AppStoreId > 0) return app.AppStoreId.ToString();
        return string.IsNullOrWhiteSpace(app.BundleId)
            ? null
            : "b:" + app.BundleId.Trim().ToLowerInvariant();
    }

    /// <summary>
    /// Keys under which a size is stored: the exact build first, then the app on its own.
    /// Lookups walk them in this order, so a size measured from the very build being
    /// downloaded always wins over one left from an earlier release.
    /// </summary>
    private static string[] LearnedKeys(string identity, string? version)
        => string.IsNullOrWhiteSpace(version)
            ? new[] { identity }
            : new[] { $"{identity}@{version.Trim()}", identity };

    /// <summary>Previously measured size for this build, or 0 if not known yet.</summary>
    private long GetLearnedSize(AppEntry app)
    {
        var identity = LearnedIdentity(app);
        if (identity is null) return 0;

        lock (LearnedSizesLock)
        {
            var table = LoadLearnedSizes();
            foreach (var key in LearnedKeys(identity, app.LatestVersion))
                if (table.TryGetValue(key, out var bytes) && bytes > 0) return bytes;
            return 0;
        }
    }

    /// <summary>
    /// Size of an IPA for this app that is already sitting in the local Apps folder, or 0
    /// when there is none. Returns the file's real length, so it is exact whenever the app
    /// has not been updated since - and a close estimate when it has.
    /// </summary>
    private static long TrySizeOfExistingCopy(AppEntry app)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(app.LocalIpaPath)) return 0;

            var info = new FileInfo(app.LocalIpaPath);
            // Anything under a megabyte is a truncated leftover, not an app.
            return info.Exists && info.Length > 1_048_576 ? info.Length : 0;
        }
        catch
        {
            // Only a seed for the progress bar; an unreadable path is not worth reporting.
            return 0;
        }
    }

    /// <summary>
    /// Looks up an app's IPA size (bytes) from the public iTunes Lookup API by its
    /// App Store id. Returns 0 on any failure. Only used as an early seed — the
    /// progress bar's own total supersedes it as soon as the transfer starts.
    ///
    /// The lookup is tried against several storefronts because the API answers per
    /// country: an app that is not sold in the queried storefront returns zero
    /// results. A plain lookup hits the US storefront, so apps published only in
    /// other regions used to yield no size at all — leaving the transfer with no
    /// total, hence no percentage and a progress bar that never filled.
    /// </summary>
    private async Task<long> TryLookupFileSizeAsync(AppEntry app, CancellationToken ct)
    {
        // A size measured from an earlier download of this exact app beats the catalog:
        // it is the real file, not the generic-device figure, and it is the only source
        // for delisted apps that the catalog does not list at all.
        var learned = GetLearnedSize(app);
        if (learned > 0) return learned;

        // Apple's lookup takes either an id or a bundle identifier. The second form is what
        // makes this work at all for entries that carry no store id, which is every app
        // queued by bundle identifier; without it those downloads had no total to ask for.
        var query = app.AppStoreId > 0
            ? $"id={app.AppStoreId}"
            : string.IsNullOrWhiteSpace(app.BundleId)
                ? null
                : $"bundleId={Uri.EscapeDataString(app.BundleId.Trim())}";
        if (query is null) return 0;

        foreach (var storefront in ItunesStorefront.Candidates)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeoutCts.CancelAfter(TimeSpan.FromSeconds(6));

                // No entity filter: on a lookup it can drop an app the storefront carries,
                // which would leave this download with no size and no progress percentage.
                var url = $"https://itunes.apple.com/lookup?{query}"
                          + ItunesStorefront.CountryParam(storefront);
                using var response = await _http.GetAsync(url, timeoutCts.Token).ConfigureAwait(false);
                response.EnsureSuccessStatusCode();

                await using var body = await response.Content.ReadAsStreamAsync(timeoutCts.Token).ConfigureAwait(false);
                using var doc = await JsonDocument.ParseAsync(body, cancellationToken: timeoutCts.Token).ConfigureAwait(false);

                if (doc.RootElement.TryGetProperty("results", out var results))
                {
                    foreach (var item in results.EnumerateArray())
                    {
                        if (!item.TryGetProperty("fileSizeBytes", out var size)) continue;
                        var bytes = size.ValueKind == JsonValueKind.String
                            ? long.TryParse(size.GetString(), out var parsed) ? parsed : 0
                            : size.GetInt64();
                        if (bytes > 0) return bytes;
                    }
                }

                // Reached only when this storefront simply doesn't carry the app;
                // continue with the next one.
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch { /* network/timeout on this storefront — try the next */ }
        }

        // Every storefront came back empty (a delisted app has no catalog entry
        // anywhere). The caller falls back to a bytes-only, indeterminate display.
        return 0;
    }

    /// <summary>
    /// Decides whether an archive already at the destination can stand in for a fresh
    /// download, and returns it when so. Only used in <see cref="ResumeMode.KeepPartialFiles"/>.
    ///
    /// Deliberately conservative — the failure this must never cause is a half-written or
    /// wrongly-licensed file being installed and then not launching, which is far worse
    /// than paying for a download again. An archive qualifies only when it:
    ///   * opens as a valid zip whose licence blobs are present (the check that catches a
    ///     truncated file, since a cut-off zip has no readable central directory), and
    ///   * belongs to the signed-in Apple ID, and
    ///   * matches the size learned from a previous successful download of this build,
    ///     when such a size is known.
    /// Anything else returns null and the normal download path takes over.
    /// </summary>
    private FileInfo? TryReuseExistingArchive(AppEntry app, string outputPath)
    {
        try
        {
            if (!File.Exists(outputPath)) return null;

            var info = new FileInfo(outputPath);
            if (info.Length <= 0) return null;

            // A known size that disagrees means this is a partial file from an interrupted
            // attempt (or a different build), so it cannot be handed back as finished.
            var learned = GetLearnedSize(app);
            if (learned > 0 && info.Length != learned)
            {
                AppLog.Info($"Keeping partial '{info.Name}' ({info.Length / 1048576.0:F1}MB of " +
                            $"{learned / 1048576.0:F1}MB) but re-downloading: it is incomplete.");
                return null;
            }

            if (IpaLicense.BelongsToAnotherAccount(outputPath, _auth.CurrentAccount?.Email, out _))
                return null;

            var license = IpaLicense.Inspect(outputPath);

            // ReadError means the zip directory could not be read, which is exactly what a
            // truncated download looks like. Unlike elsewhere — where an unreadable archive
            // is merely logged — here it must veto reuse: proceeding would install a file
            // that was never finished.
            if (license.ReadError is not null
                || license.IsDefinitelyUnlicensed
                || license.IsPartiallyLicensed)
            {
                AppLog.Info($"Not reusing '{info.Name}': {license.Describe()}");
                return null;
            }

            AppLog.Info($"Reusing the copy of {app.Name} already on disk " +
                        $"({info.Length / 1048576.0:F1}MB) instead of downloading it again.");
            app.FileSizeBytes = info.Length;
            return info;
        }
        catch (Exception ex)
        {
            // Reuse is an optimisation; if anything about the probe fails, download normally.
            AppLog.Warn($"Could not verify the existing copy of {app.Name}, downloading it again: {ex.Message}");
            return null;
        }
    }

    /// <summary>Deletes a stale target file and any leftover partial variants
    /// (name.ipa, name.ipa.part, name.ipa.tmp, …) so a prior attempt can't be
    /// mistaken for live progress. Retries briefly: a just-killed ipatool may
    /// still hold the handle for a moment.</summary>
    private static void TryDeleteStaleFiles(string outputPath)
    {
        DeleteWithRetry(outputPath);

        var dir = Path.GetDirectoryName(outputPath);
        var fileName = Path.GetFileName(outputPath);
        if (dir is null || !Directory.Exists(dir)) return;

        try
        {
            foreach (var f in Directory.GetFiles(dir, fileName + ".*"))
                DeleteWithRetry(f);
        }
        catch { /* best effort */ }
    }

    private static void TryCleanStaging(string stagingDir)
    {
        if (!Directory.Exists(stagingDir)) return;
        try
        {
            foreach (var f in Directory.GetFiles(stagingDir, "*", SearchOption.AllDirectories))
                DeleteWithRetry(f);

            try { Directory.Delete(stagingDir, recursive: true); } catch { }

            var parent = Path.GetDirectoryName(stagingDir);
            if (parent is not null && string.Equals(Path.GetFileName(parent), ".staging", StringComparison.OrdinalIgnoreCase) && Directory.Exists(parent))
            {
                if (!Directory.EnumerateFileSystemEntries(parent).Any())
                {
                    try { Directory.Delete(parent); } catch { }
                }
            }
        }
        catch { /* best effort */ }
    }

    private static void DeleteWithRetry(string path)
    {
        for (var i = 0; i < 4; i++)
        {
            try
            {
                if (!File.Exists(path)) return;
                File.Delete(path);
                return;
            }
            catch
            {
                Thread.Sleep(120);
            }
        }
    }

    /// <summary>Searches the App Store (ipatool search).</summary>
    public async Task<IReadOnlyList<AppEntry>> SearchAsync(string term, int limit = 20, CancellationToken ct = default)
    {
        IpatoolProfile.RepairCookieJar(_tools);

        var result = await _runner.RunAsync(
            _tools.IpatoolPath,
            new[] { "search", term, "-l", limit.ToString(), "--keychain-passphrase", _auth.ActiveKeychainPassphrase,
                    "--format", "json" },
            closeStdin: true,
            workingDirectory: _tools.IpatoolWorkingDirectory,
            environment: _tools.IpatoolEnvironment,
            ct: ct).ConfigureAwait(false);

        var apps = new List<AppEntry>();
        if (!result.Success) return apps;

        if (_tools.UseBetaAppleAuthentication)
        {
            try
            {
                using var document = JsonDocument.Parse(result.StdOut);
                if (document.RootElement.ValueKind != JsonValueKind.Array) return apps;
                foreach (var item in document.RootElement.EnumerateArray())
                {
                    var id = item.TryGetProperty("id", out var idElement) ? idElement.GetInt64() : 0;
                    var name = item.TryGetProperty("name", out var nameElement) ? nameElement.GetString() : null;
                    if (id == 0 || string.IsNullOrWhiteSpace(name)) continue;
                    apps.Add(new AppEntry
                    {
                        Name = name!,
                        AppStoreId = id,
                        BundleId = item.TryGetProperty("bundle_id", out var bundle) ? bundle.GetString() : null,
                        LatestVersion = item.TryGetProperty("version", out var version) ? version.GetString() : null,
                    });
                }
            }
            catch (JsonException) { }
            return apps;
        }

        foreach (var line in result.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!line.StartsWith('{')) continue;
            try
            {
                using var doc = JsonDocument.Parse(line);
                if (!doc.RootElement.TryGetProperty("apps", out var array)) continue;

                foreach (var item in array.EnumerateArray())
                {
                    var id = item.TryGetProperty("id", out var idEl) ? idEl.GetInt64() : 0;
                    var name = item.TryGetProperty("name", out var nameEl) ? nameEl.GetString() : null;
                    if (id == 0 || name is null) continue;

                    apps.Add(new AppEntry
                    {
                        Name = name,
                        AppStoreId = id,
                        BundleId = item.TryGetProperty("bundleID", out var b) ? b.GetString() : null,
                        LatestVersion = item.TryGetProperty("version", out var v) ? v.GetString() : null,
                    });
                }
            }
            catch (JsonException) { }
        }
        return apps;
    }

    private async Task<string?> ResolveExternalVersionIdAsync(long appId, CancellationToken ct)
    {
        foreach (var storefront in ItunesStorefront.Candidates)
        {
            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(TimeSpan.FromSeconds(6));
                var cc = string.IsNullOrEmpty(storefront) ? "us" : storefront;
                var url = $"https://uclient-api.itunes.apple.com/WebObjects/MZStorePlatform.woa/wa/lookup?version=2&id={appId}&p=mdm-lockup&caller=MDM&platform=iphone&l=en&cc={cc}";
                using var response = await _http.GetAsync(url, cts.Token).ConfigureAwait(false);
                response.EnsureSuccessStatusCode();
                await using var stream = await response.Content.ReadAsStreamAsync(cts.Token).ConfigureAwait(false);
                using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cts.Token).ConfigureAwait(false);
                if (!doc.RootElement.TryGetProperty("results", out var results) || results.ValueKind != JsonValueKind.Object
                    || !results.TryGetProperty(appId.ToString(), out var entry) || !entry.TryGetProperty("offers", out var offers)
                    || offers.ValueKind != JsonValueKind.Array || offers.GetArrayLength() == 0
                    || !offers[0].TryGetProperty("version", out var version) || !version.TryGetProperty("externalId", out var externalId))
                    continue;
                if (externalId.ValueKind == JsonValueKind.Number) return externalId.GetInt64().ToString();
                var text = externalId.GetString();
                if (!string.IsNullOrWhiteSpace(text)) return text;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (OperationCanceledException) { /* timeout on this storefront — try the next */ }
            catch (Exception ex) { AppLog.Warn($"catalog lookup failed for {appId}: {ex.Message}"); }
        }
        return null;
    }

    /// <summary>
    /// Lists available external version identifiers along with failure/session-expiry status.
    /// Retries once on cookie-jar failure and attempts silent re-authentication once on expiry.
    /// </summary>
    public async Task<ListVersionsResult> ListVersionsWithStatusAsync(long appId, CancellationToken ct = default)
    {
        var cookieRetried = false;
        var sessionRenewed = false;

        while (true)
        {
            var args = new[]
            {
                "list-versions", "-i", appId.ToString(),
                "--keychain-passphrase", _auth.ActiveKeychainPassphrase,
                "--format", "json",
            };
            IpatoolProfile.RepairCookieJar(_tools, force: cookieRetried);

            var result = await _runner.RunAsync(
                _tools.IpatoolPath,
                args,
                closeStdin: true,
                workingDirectory: _tools.IpatoolWorkingDirectory,
                environment: _tools.IpatoolEnvironment,
                ct: ct).ConfigureAwait(false);

            var output = result.CombinedOutput;

            if (!result.Success && !cookieRetried && IpatoolProfile.IsCookieJarFailure(output))
            {
                cookieRetried = true;
                continue;
            }

            if (AuthService.IsStoreSessionExpiredError(output))
            {
                if (!sessionRenewed && _auth.CanReauthenticate)
                {
                    sessionRenewed = true;
                    if (await _auth.TryReauthenticateAsync(ct).ConfigureAwait(false))
                        continue;
                }

                AppLog.Warn($"list-versions {appId}: {SessionExpiredDetail} ({ExtractError(output)})");
                return ListVersionsResult.Expired(output);
            }

            if (!result.Success)
            {
                var raw = ExtractError(output);
                AppLog.Warn($"list-versions {appId} failed: {raw}");
                return ListVersionsResult.Fail(DescribeStoreFailure(output), output);
            }

            var versions = new List<string>();
            foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (!line.StartsWith('{')) continue;
                try
                {
                    using var doc = JsonDocument.Parse(line);
                    if (doc.RootElement.TryGetProperty("externalVersionIdentifiers", out var array))
                    {
                        versions.AddRange(array.EnumerateArray()
                            .Select(v => v.ToString())
                            .Where(v => !string.IsNullOrEmpty(v)));
                    }
                    else if (doc.RootElement.TryGetProperty("versions", out var array2))
                    {
                        versions.AddRange(array2.EnumerateArray()
                            .Select(item => item.TryGetProperty("external_version_id", out var id) ? id.GetString() : null)
                            .Where(id => !string.IsNullOrWhiteSpace(id))
                            .Select(id => id!));
                    }
                }
                catch (JsonException) { }
            }

            if (versions.Count == 0
                && (output.Contains("empty songlist", StringComparison.OrdinalIgnoreCase)
                    || output.Contains("failuretype 5002", StringComparison.OrdinalIgnoreCase)))
            {
                AppLog.Warn($"list-versions {appId} returned empty songList: {ExtractError(output)}");
                return ListVersionsResult.Fail(DescribeStoreFailure(output), output);
            }

            return ListVersionsResult.Ok(versions);
        }
    }

    /// <summary>Lists available external version identifiers (ipatool v3+ only).</summary>
    public async Task<IReadOnlyList<string>> ListVersionsAsync(long appId, CancellationToken ct = default)
    {
        var result = await ListVersionsWithStatusAsync(appId, ct).ConfigureAwait(false);
        return result.Versions;
    }

    // ---- Parsing helpers --------------------------------------------------------

    private static bool TryParseNumber(string raw, out double value) =>
        double.TryParse(raw.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out value);

    private static long ToBytes(double value, string? unit)
    {
        if (string.IsNullOrEmpty(unit)) return (long)value;
        return unit.ToLowerInvariant() switch
        {
            "b" => (long)value,
            "kb" or "kib" => (long)(value * 1024d),
            "mb" or "mib" => (long)(value * 1024d * 1024d),
            "gb" or "gib" => (long)(value * 1024d * 1024d * 1024d),
            _ => (long)value,
        };
    }

    // Russian Cyrillic -> Latin transliteration table (covers the common case
    // for App Store names shown to Russian users). Anything not covered here
    // and not already ASCII is dropped.
    private static readonly Dictionary<char, string> Translit = new()
    {
        ['а']="a",['б']="b",['в']="v",['г']="g",['д']="d",['е']="e",['ё']="e",
        ['ж']="zh",['з']="z",['и']="i",['й']="y",['к']="k",['л']="l",['м']="m",
        ['н']="n",['о']="o",['п']="p",['р']="r",['с']="s",['т']="t",['у']="u",
        ['ф']="f",['х']="h",['ц']="ts",['ч']="ch",['ш']="sh",['щ']="sch",
        ['ъ']="",['ы']="y",['ь']="",['э']="e",['ю']="yu",['я']="ya",
    };

    /// <summary>
    /// Produces a strictly ASCII, filesystem-safe token from an arbitrary app
    /// name. Cyrillic is transliterated; every remaining non-[A-Za-z0-9] run is
    /// collapsed to a single underscore. Returns "" when nothing usable remains.
    /// </summary>
    private static string MakeAsciiSafeName(string input)
    {
        if (string.IsNullOrWhiteSpace(input)) return "";

        var sb = new System.Text.StringBuilder(input.Length);
        foreach (var ch in input)
        {
            if (ch <= 0x7F && (char.IsLetterOrDigit(ch) || ch is '.' or '-' or '_'))
            {
                sb.Append(ch);
            }
            else if (Translit.TryGetValue(char.ToLowerInvariant(ch), out var mapped))
            {
                // Preserve capitalisation of the first letter for readability.
                if (char.IsUpper(ch) && mapped.Length > 0)
                    sb.Append(char.ToUpperInvariant(mapped[0])).Append(mapped.AsSpan(1));
                else
                    sb.Append(mapped);
            }
            else
            {
                sb.Append('_');
            }
        }

        // Collapse repeated / leading / trailing underscores.
        var collapsed = Regex.Replace(sb.ToString(), "_+", "_");
        return collapsed.Trim('_', '.');
    }

    /// <summary>
    /// Recovers the actual .ipa path when it differs from the requested one.
    /// Handles both JSON output (older code path) and plain text.
    /// </summary>
    private static string? ResolveOutputPath(string output, string requestedPath)
    {
        // JSON form: {"output":"..."}
        foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!line.StartsWith('{')) continue;
            try
            {
                using var doc = JsonDocument.Parse(line);
                if (doc.RootElement.TryGetProperty("output", out var path))
                {
                    var value = path.GetString();
                    if (!string.IsNullOrEmpty(value) && File.Exists(value)) return value;
                }
            }
            catch (JsonException) { }
        }

        // Text form: any absolute .ipa path mentioned in the output.
        foreach (Match m in IpaPathRegex().Matches(output))
        {
            var candidate = m.Groups[1].Value.Trim();
            if (File.Exists(candidate)) return candidate;
        }

        return File.Exists(requestedPath) ? requestedPath : null;
    }

    /// <summary>
    /// Extracts a compact error message. Works for JSON output and for plain text
    /// (text mode is now used for downloads, where the whole log would otherwise be
    /// dumped into the UI).
    /// </summary>
    private static string ExtractError(string output)
    {
        var lines = output
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(l => l.Length > 0)
            .ToList();

        // JSON form: {"error":"..."}
        foreach (var line in lines)
        {
            if (!line.StartsWith('{')) continue;
            try
            {
                using var doc = JsonDocument.Parse(line);
                if (doc.RootElement.TryGetProperty("error", out var err))
                    return Trim(err.GetString() ?? line);
            }
            catch (JsonException) { }
        }

        // Text form: prefer lines that actually mention a failure.
        var flagged = lines
            .Where(l => l.Contains("error", StringComparison.OrdinalIgnoreCase)
                     || l.Contains("failed", StringComparison.OrdinalIgnoreCase)
                     || l.Contains("fatal", StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (flagged.Count > 0)
            return Trim(string.Join(" · ", flagged.TakeLast(2)));

        if (lines.Count > 0)
            return Trim(string.Join(" · ", lines.TakeLast(2)));

        return "Unknown error";

        static string Trim(string s)
        {
            s = s.Trim();
            return s.Length <= 400 ? s : s[..400] + "…";
        }
    }
}
