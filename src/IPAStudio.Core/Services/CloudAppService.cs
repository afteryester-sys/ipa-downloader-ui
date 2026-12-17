using IPAStudio.Core.Diagnostics;
using IPAStudio.Core.Models;

namespace IPAStudio.Core.Services;

/// <summary>
/// Scans a connected device for offloaded / cloud-placeholder apps, checks which of them
/// are unavailable in the public App Store, identifies the device owner's Apple ID,
/// cross-references them against the signed-in Apple ID's purchase history so delisted
/// apps resolve their exact numeric App Store ID, and prepares restore entries that try
/// Apple's original binary first before falling back to manual catalog replacement.
/// </summary>
public sealed class CloudAppService
{
    private readonly InstallService _install;
    private readonly CatalogService _catalog;
    private readonly DeviceService _devices;
    private readonly AuthService? _auth;
    private readonly DownloadService? _download;

    public CloudAppService(
        InstallService install,
        CatalogService catalog,
        DeviceService devices,
        AuthService? auth = null,
        DownloadService? download = null)
    {
        _install = install;
        _catalog = catalog;
        _devices = devices;
        _auth = auth;
        _download = download;
    }

    /// <summary>
    /// Scans the device for cloud/offloaded apps and checks their App Store availability.
    /// </summary>
    public async Task<CloudAppScanResult> ScanAsync(
        string udid,
        string? deviceAppleId = null,
        IProgress<string>? stageProgress = null,
        CancellationToken ct = default)
    {
        stageProgress?.Report("L.OnDevice.Cloud.StageDevice");
        var deviceScan = await _install.ScanCloudAppsAsync(udid, ct).ConfigureAwait(false);

        var ownerAppleId = deviceScan.DetectedOwnerAppleId;
        if (string.IsNullOrWhiteSpace(ownerAppleId) && IsEmail(deviceAppleId))
            ownerAppleId = deviceAppleId!.Trim();

        if (string.IsNullOrWhiteSpace(ownerAppleId))
        {
            try
            {
                var readId = await _devices.TryReadAppleIdAsync(udid, ct).ConfigureAwait(false);
                if (IsEmail(readId)) ownerAppleId = readId!.Trim();
            }
            catch (OperationCanceledException) { throw; }
            catch { /* optional best-effort */ }
        }

        if (deviceScan.CloudApps.Count == 0)
        {
            return new CloudAppScanResult
            {
                Udid = udid,
                CloudApps = Array.Empty<CloudAppItem>(),
                DetectedOwnerAppleId = ownerAppleId,
                StoreCheckSucceeded = true,
            };
        }

        stageProgress?.Report("L.OnDevice.Cloud.StageStoreCheck");

        var ids = deviceScan.CloudApps
            .Where(a => a.StoreItemId is > 0)
            .Select(a => a.StoreItemId!.Value)
            .Distinct()
            .ToList();

        var bundles = deviceScan.CloudApps
            .Select(a => a.BundleId)
            .Where(b => !string.IsNullOrWhiteSpace(b))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var availability = await _catalog
            .CheckStoreAvailabilityAsync(ids, bundles, ct)
            .ConfigureAwait(false);

        var scanResult = BuildScanResult(udid, deviceScan.CloudApps, ownerAppleId, availability, _catalog);

        // 2. For apps missing a numeric AppStoreId in the regional storefront (e.g. removed from
        //    RU App Store but still listed in US like DJI Mimo), probe global storefronts ONLY to
        //    resolve the numeric AppStoreId without changing Availability (stays UnavailableInAppStore).
        var unresolvedBundles = scanResult.CloudApps
            .Where(i => i.EffectiveStoreItemId is null && !string.IsNullOrWhiteSpace(i.DeviceApp.BundleId))
            .Select(i => i.DeviceApp.BundleId)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (unresolvedBundles.Count > 0)
        {
            try
            {
                var globalLookup = await _catalog
                    .CheckStoreAvailabilityAsync(
                        Array.Empty<long>(),
                        unresolvedBundles,
                        ct,
                        storefronts: ItunesStorefront.Candidates)
                    .ConfigureAwait(false);

                foreach (var item in scanResult.CloudApps)
                {
                    if (item.GlobalLookupStoreId is > 0) continue;
                    if (globalLookup.FoundByBundleId.TryGetValue(item.DeviceApp.BundleId, out var globalEntry)
                        && globalEntry.AppStoreId > 0)
                    {
                        item.GlobalLookupStoreId = globalEntry.AppStoreId;
                    }
                }
            }
            catch (OperationCanceledException) { throw; }
            catch { /* optional best-effort */ }
        }

        // 3. Fast zero-wait check: if full purchase history is ALREADY warm in memory for the
        //    signed-in Apple ID, match immediately (~0ms). Otherwise return the cloud app list
        //    right away so the UI displays apps immediately and runs purchase checking in parallel
        //    with an animated loading indicator on each row!
        string? checkedPurchasesEmail = null;
        if (_auth is { IsAuthenticated: true } && _download is not null
            && _download.TryGetCachedFullPurchases(out var cachedPurchases, out var cachedEmail)
            && !string.IsNullOrWhiteSpace(cachedEmail))
        {
            await _catalog.HydratePurchaseBundleIdsLocalAsync(cachedPurchases, ct).ConfigureAwait(false);
            ApplyPurchaseMatches(scanResult.CloudApps, cachedPurchases, cachedEmail!);
            if (scanResult.CloudApps.All(i => i.IsOwnedBySignedInAccount))
            {
                checkedPurchasesEmail = cachedEmail;
                AppLog.Info(
                    $"Cloud purchases match (cached {cachedEmail}): {scanResult.CloudApps.Count}/{scanResult.CloudApps.Count} matched");
            }
        }

        return new CloudAppScanResult
        {
            Udid = scanResult.Udid,
            CloudApps = scanResult.CloudApps,
            DetectedOwnerAppleId = scanResult.DetectedOwnerAppleId,
            StoreCheckSucceeded = scanResult.StoreCheckSucceeded,
            PurchasesCheckedForAccount = checkedPurchasesEmail,
        };
    }

    /// <summary>
    /// Cross-references an existing list of <see cref="CloudAppItem"/>s against the currently
    /// signed-in Apple ID's full purchase history without re-scanning the USB device.
    /// Runs local hydration first and only queries iTunes for unmatched apps (stopping early
    /// as soon as all cloud apps match).
    /// </summary>
    public async Task<string?> EnrichWithSignedInPurchasesAsync(
        IReadOnlyList<CloudAppItem> items,
        bool forceRefresh = false,
        CancellationToken ct = default)
    {
        if (items.Count == 0 || _auth is not { IsAuthenticated: true } || _download is null)
            return null;

        try
        {
            var (purchases, email, ok) = await _download
                .GetCachedFullPurchasesAsync(forceRefresh, ct)
                .ConfigureAwait(false);
            if (!ok || string.IsNullOrWhiteSpace(email))
                return null;

            await _catalog.HydratePurchaseBundleIdsLocalAsync(purchases, ct).ConfigureAwait(false);
            ApplyPurchaseMatches(items, purchases, email);

            // Only hit iTunes network batches if any cloud app is STILL unmatched after local + name matching,
            // and stop early the moment every cloud app is matched!
            if (items.Any(i => !i.IsOwnedBySignedInAccount))
            {
                await _catalog.HydratePurchaseBundleIdsAsync(
                    purchases,
                    ct,
                    shouldStopEarly: () =>
                    {
                        ApplyPurchaseMatches(items, purchases, email);
                        return items.All(i => i.IsOwnedBySignedInAccount);
                    }).ConfigureAwait(false);
                ApplyPurchaseMatches(items, purchases, email);
            }

            var matchedCount = items.Count(i => i.IsOwnedBySignedInAccount);
            AppLog.Info(
                $"Cloud purchases match ({email}): {matchedCount}/{items.Count} cloud app(s) matched " +
                $"against {purchases.Count} purchase(s)");

            return email;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            AppLog.Warn($"Cloud purchases enrichment skipped: {ex.Message}");
            return null;
        }
    }

    internal static void ApplyPurchaseMatches(
        IReadOnlyList<CloudAppItem> items,
        IReadOnlyList<PurchasedApp> purchases,
        string accountEmail)
    {
        foreach (var item in items)
        {
            item.PurchasesCheckedForAccount = accountEmail;
            item.PurchasedAppStoreId = null;
            item.PurchasedByAccount = null;

            var match = MatchPurchase(
                item.DeviceApp.BundleId,
                item.DeviceApp.Name,
                item.EffectiveStoreItemId,
                purchases);

            if (match is not null && match.AppStoreId > 0)
            {
                item.PurchasedAppStoreId = match.AppStoreId;
                item.PurchasedByAccount = accountEmail;
            }
        }
    }

    /// <summary>
    /// Matches a device/cloud app against an Apple ID's <see cref="PurchasedApp"/> history.
    /// Tier 1: exact numeric AppStoreId.
    /// Tier 2: exact BundleId (case-insensitive).
    /// Tier 3: conservative normalized name matching (never overriding a conflicting known BundleId).
    /// </summary>
    internal static PurchasedApp? MatchPurchase(
        string? bundleId,
        string? appName,
        long? knownStoreId,
        IReadOnlyList<PurchasedApp> purchases)
    {
        if (purchases.Count == 0) return null;

        // Tier 1: exact numeric AppStoreId
        if (knownStoreId is > 0)
        {
            var byId = purchases.FirstOrDefault(p => p.AppStoreId == knownStoreId.Value);
            if (byId is not null) return byId;
        }

        // Tier 2: exact BundleId (case-insensitive)
        var cleanBundle = bundleId?.Trim();
        if (!string.IsNullOrWhiteSpace(cleanBundle))
        {
            var byBundle = purchases.FirstOrDefault(p =>
                !string.IsNullOrWhiteSpace(p.BundleId) &&
                string.Equals(p.BundleId.Trim(), cleanBundle, StringComparison.OrdinalIgnoreCase));
            if (byBundle is not null) return byBundle;
        }

        // Tier 3: normalized Name matching (strictly excluding purchases whose known BundleId conflicts)
        var normAppName = NormalizeAppTitle(appName);
        if (normAppName.Length < 2) return null;

        bool BundleCompatible(PurchasedApp p) =>
            string.IsNullOrWhiteSpace(cleanBundle)
            || string.IsNullOrWhiteSpace(p.BundleId)
            || string.Equals(p.BundleId.Trim(), cleanBundle, StringComparison.OrdinalIgnoreCase);

        // 3a: exact normalized title match (plus compact alphanumeric match for hyphen/space variants like "T-Birds" <-> "TBirds")
        var exactMatches = purchases
            .Where(p => BundleCompatible(p)
                        && string.Equals(NormalizeAppTitle(p.Name), normAppName, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (exactMatches.Count == 1) return exactMatches[0];
        if (exactMatches.Count > 1)
            return exactMatches.OrderByDescending(p => p.PurchaseDate ?? DateTimeOffset.MinValue).First();

        var compactAppName = CompactAlnum(normAppName);
        if (compactAppName.Length >= 4)
        {
            var compactMatches = purchases
                .Where(p => BundleCompatible(p)
                            && string.Equals(CompactAlnum(p.Name), compactAppName, StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (compactMatches.Count == 1) return compactMatches[0];
        }

        // 3b: delimiter-bounded prefix match (e.g. "MAX: мессенджер" or "DJI Mimo — Editor" for "MAX" / "DJI Mimo")
        var prefixMatches = purchases
            .Where(p => BundleCompatible(p) && HasDelimitedTitlePrefix(NormalizeAppTitle(p.Name), normAppName))
            .ToList();
        if (prefixMatches.Count == 1) return prefixMatches[0];

        // 3c: standalone token match inside title (e.g. "Авито (Аукцион Au.ru)" for "Au" / "org.reactjs.native.prod.AuReactNativeApp")
        var tokenMatches = purchases
            .Where(p => BundleCompatible(p) && ContainsStandaloneToken(p.Name, normAppName))
            .ToList();
        if (tokenMatches.Count == 1)
        {
            // For 2-char names (e.g. "Au", "VK", "OK"), require either exact prefix/suffix or BundleId corroboration
            if (normAppName.Length >= 3 ||
                (!string.IsNullOrWhiteSpace(cleanBundle) &&
                 cleanBundle.Contains(normAppName, StringComparison.OrdinalIgnoreCase)))
            {
                return tokenMatches[0];
            }
        }

        return null;
    }

    private static string NormalizeAppTitle(string? title)
    {
        if (string.IsNullOrWhiteSpace(title)) return "";
        var sb = new System.Text.StringBuilder(title.Length);
        var prevSpace = false;
        foreach (var ch in title.Trim())
        {
            if (ch is '\u200E' or '\u200F' or '\u200B' or '\uFEFF') continue;
            var c = ch == '\u00A0' ? ' ' : ch;
            if (char.IsWhiteSpace(c))
            {
                if (!prevSpace)
                {
                    sb.Append(' ');
                    prevSpace = true;
                }
            }
            else
            {
                sb.Append(c);
                prevSpace = false;
            }
        }
        return sb.ToString().Trim();
    }

    private static bool HasDelimitedTitlePrefix(string candidateNorm, string needleNorm)
    {
        if (candidateNorm.Length <= needleNorm.Length) return false;
        if (!candidateNorm.StartsWith(needleNorm, StringComparison.OrdinalIgnoreCase)) return false;

        var rest = candidateNorm.AsSpan(needleNorm.Length);
        var first = rest[0];
        if (first is ':' or '-' or '–' or '—' or '(' or ',' or '.' or '/' or '|')
            return true;

        if (first == ' ')
        {
            var trimmed = rest.TrimStart();
            if (trimmed.Length > 0 && trimmed[0] is ':' or '-' or '–' or '—' or '(' or '|' or '/')
                return true;
        }
        return false;
    }

    private static string CompactAlnum(string? title)
    {
        if (string.IsNullOrWhiteSpace(title)) return "";
        var sb = new System.Text.StringBuilder(title.Length);
        foreach (var ch in title)
        {
            if (char.IsLetterOrDigit(ch))
                sb.Append(char.ToLowerInvariant(ch));
        }
        return sb.ToString();
    }

    private static bool ContainsStandaloneToken(string? title, string needleNorm)
    {
        if (string.IsNullOrWhiteSpace(title) || string.IsNullOrWhiteSpace(needleNorm)) return false;
        var tokens = System.Text.RegularExpressions.Regex.Split(title, @"[^\p{L}\p{Nd}]+");
        foreach (var t in tokens)
        {
            if (t.Length > 0 && string.Equals(t, needleNorm, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    internal static CloudAppScanResult BuildScanResult(
        string udid,
        IReadOnlyList<InstalledApp> cloudApps,
        string? ownerAppleId,
        CatalogService.StoreAvailabilityLookupResult availability,
        CatalogService catalog)
    {
        var items = new List<CloudAppItem>(cloudApps.Count);

        foreach (var app in cloudApps)
        {
            AppEntry? storeEntry = null;
            if (app.StoreItemId is > 0 && availability.FoundById.TryGetValue(app.StoreItemId.Value, out var byId))
                storeEntry = byId;
            else if (availability.FoundByBundleId.TryGetValue(app.BundleId, out var byBundle))
                storeEntry = byBundle;

            var idLookupFailed = app.StoreItemId is > 0
                && (availability.FailedIds?.Contains(app.StoreItemId.Value) ?? false);
            var bundleLookupFailed = !string.IsNullOrWhiteSpace(app.BundleId)
                && (availability.FailedBundleIds?.Contains(app.BundleId) ?? false);
            var itemLookupConfirmedAbsent = availability.NetworkSucceeded && !idLookupFailed && !bundleLookupFailed;

            var status = storeEntry is not null
                ? CloudAppAvailability.AvailableInAppStore
                : !string.IsNullOrWhiteSpace(app.PlaceholderFailureReason) || itemLookupConfirmedAbsent
                    ? CloudAppAvailability.UnavailableInAppStore
                    : CloudAppAvailability.CheckFailed;

            items.Add(new CloudAppItem
            {
                DeviceApp = app,
                Availability = status,
                StoreEntry = storeEntry,
                KnownCatalogStoreId = catalog.FindKnownAppStoreId(app.BundleId),
            });
        }

        var ordered = items
            .OrderBy(i => i.IsUnavailableInAppStore ? 0 : (i.Availability == CloudAppAvailability.CheckFailed ? 1 : 2))
            .ThenBy(i => i.DeviceApp.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();

        return new CloudAppScanResult
        {
            Udid = udid,
            CloudApps = ordered,
            DetectedOwnerAppleId = ownerAppleId,
            StoreCheckSucceeded = availability.NetworkSucceeded
                && (availability.FailedIds?.Count ?? 0) == 0
                && (availability.FailedBundleIds?.Count ?? 0) == 0,
        };
    }

    /// <summary>
    /// Filters cloud apps for display: by default shows only those unavailable in the App Store
    /// (plus any whose check failed so offline errors don't hide apps silently); when
    /// <paramref name="showAllCloudApps"/> is true, shows all cloud apps.
    /// </summary>
    public static IReadOnlyList<CloudAppItem> FilterCloudApps(
        IEnumerable<CloudAppItem> items,
        bool showAllCloudApps,
        string? searchText)
    {
        var needle = (searchText ?? "").Trim();

        return items.Where(item =>
        {
            if (!showAllCloudApps && item.Availability == CloudAppAvailability.AvailableInAppStore)
                return false;

            if (needle.Length == 0)
                return true;

            return item.DeviceApp.Name.Contains(needle, StringComparison.CurrentCultureIgnoreCase)
                || item.DeviceApp.BundleId.Contains(needle, StringComparison.OrdinalIgnoreCase);
        }).ToList();
    }

    /// <summary>
    /// Builds an <see cref="AppEntry"/> for restoring a cloud app via <see cref="QueueService"/>.
    /// Unless the user has explicitly selected a <paramref name="manualReplacement"/>, this always
    /// targets the original app on Apple's servers first (using the device's store ID, a known
    /// bundle-to-store-ID mapping, or the bundle ID directly).
    /// </summary>
    public static AppEntry BuildRestoreEntry(CloudAppItem item, AppEntry? manualReplacement = null)
    {
        if (manualReplacement is not null)
        {
            return new AppEntry
            {
                Name = manualReplacement.Name,
                AppStoreId = manualReplacement.AppStoreId,
                BundleId = manualReplacement.BundleId,
                LatestVersion = manualReplacement.LatestVersion ?? item.DeviceApp.Version,
                IconUrl = manualReplacement.IconUrl,
                IconUrlLarge = manualReplacement.IconUrlLarge,
                CachedIconPath = manualReplacement.CachedIconPath,
                Developer = manualReplacement.Developer,
                Category = manualReplacement.Category,
                FileSizeBytes = manualReplacement.FileSizeBytes,
                MinimumOsVersion = manualReplacement.MinimumOsVersion,
            };
        }

        if (item.StoreEntry is not null && item.PurchasedAppStoreId is not > 0)
        {
            return new AppEntry
            {
                Name = item.StoreEntry.Name,
                AppStoreId = item.StoreEntry.AppStoreId,
                BundleId = item.StoreEntry.BundleId ?? item.DeviceApp.BundleId,
                LatestVersion = item.StoreEntry.LatestVersion ?? item.DeviceApp.Version,
                IconUrl = item.StoreEntry.IconUrl,
                IconUrlLarge = item.StoreEntry.IconUrlLarge,
                CachedIconPath = item.StoreEntry.CachedIconPath,
                Developer = item.StoreEntry.Developer,
                Category = item.StoreEntry.Category,
                FileSizeBytes = item.StoreEntry.FileSizeBytes,
                MinimumOsVersion = item.StoreEntry.MinimumOsVersion,
            };
        }

        var storeId = item.EffectiveStoreItemId ?? 0;

        return new AppEntry
        {
            Name = item.StoreEntry?.Name ?? item.DeviceApp.Name,
            AppStoreId = storeId,
            BundleId = item.StoreEntry?.BundleId ?? item.DeviceApp.BundleId,
            LatestVersion = item.StoreEntry?.LatestVersion ?? item.DeviceApp.Version,
            IconUrl = item.StoreEntry?.IconUrl,
            IconUrlLarge = item.StoreEntry?.IconUrlLarge,
            CachedIconPath = item.StoreEntry?.CachedIconPath,
            Developer = item.StoreEntry?.Developer,
            Category = item.StoreEntry?.Category,
            FileSizeBytes = item.StoreEntry?.FileSizeBytes,
            MinimumOsVersion = item.StoreEntry?.MinimumOsVersion,
            License = item.IsOwnedBySignedInAccount ? LicenseState.Owned : LicenseState.Unknown,
        };
    }

    private static bool IsEmail(string? s) =>
        !string.IsNullOrWhiteSpace(s) && s.Contains('@') && !s.Contains(' ');
}
