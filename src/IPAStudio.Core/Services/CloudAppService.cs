using IPAStudio.Core.Models;

namespace IPAStudio.Core.Services;

/// <summary>
/// Scans a connected device for offloaded / cloud-placeholder apps, checks which of them
/// are unavailable in the public App Store, identifies the device owner's Apple ID, and
/// prepares restore entries that try Apple's original binary first before falling back
/// to manual catalog replacement.
/// </summary>
public sealed class CloudAppService
{
    private readonly InstallService _install;
    private readonly CatalogService _catalog;
    private readonly DeviceService _devices;

    public CloudAppService(InstallService install, CatalogService catalog, DeviceService devices)
    {
        _install = install;
        _catalog = catalog;
        _devices = devices;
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

        return BuildScanResult(udid, deviceScan.CloudApps, ownerAppleId, availability, _catalog);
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

        if (item.StoreEntry is not null)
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

        var storeId = item.DeviceApp.StoreItemId is > 0
            ? item.DeviceApp.StoreItemId.Value
            : (item.KnownCatalogStoreId ?? 0);

        return new AppEntry
        {
            Name = item.DeviceApp.Name,
            AppStoreId = storeId,
            BundleId = item.DeviceApp.BundleId,
            LatestVersion = item.DeviceApp.Version,
        };
    }

    private static bool IsEmail(string? s) =>
        !string.IsNullOrWhiteSpace(s) && s.Contains('@') && !s.Contains(' ');
}
