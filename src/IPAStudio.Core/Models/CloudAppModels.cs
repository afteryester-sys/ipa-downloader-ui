namespace IPAStudio.Core.Models;

/// <summary>
/// Availability status of a cloud/offloaded device app in the public App Store.
/// </summary>
public enum CloudAppAvailability
{
    Unknown = 0,
    AvailableInAppStore = 1,
    UnavailableInAppStore = 2,
    CheckFailed = 3,
}

/// <summary>
/// One offloaded / cloud-placeholder app found on a connected iOS device,
/// enriched with its App Store availability check result.
/// </summary>
public sealed class CloudAppItem
{
    public required InstalledApp DeviceApp { get; init; }
    public CloudAppAvailability Availability { get; set; }
    public AppEntry? StoreEntry { get; set; }
    public long? KnownCatalogStoreId { get; init; }

    /// <summary>
    /// Numeric App Store ID discovered via global storefronts (e.g. US) when the app is
    /// unavailable in the user's regional storefront. Does not change <see cref="Availability"/>.
    /// </summary>
    public long? GlobalLookupStoreId { get; set; }

    /// <summary>
    /// Numeric App Store ID matched from the currently signed-in Apple ID's purchase history
    /// (<c>list-purchases --all</c>). Enables downloading delisted apps via <c>-i &lt;id&gt;</c>
    /// identically to the Purchases tab.
    /// </summary>
    public long? PurchasedAppStoreId { get; set; }

    /// <summary>
    /// Signed-in Apple ID email whose purchase history contains this app.
    /// </summary>
    public string? PurchasedByAccount { get; set; }

    /// <summary>
    /// Signed-in Apple ID email against whose purchase history this item was checked
    /// (non-null even when the app was not found in that account's purchases).
    /// </summary>
    public string? PurchasesCheckedForAccount { get; set; }

    public bool IsUnavailableInAppStore => Availability == CloudAppAvailability.UnavailableInAppStore;
    public bool IsOwnedBySignedInAccount => PurchasedAppStoreId is > 0 && !string.IsNullOrWhiteSpace(PurchasedByAccount);
    public bool WasCheckedAgainstPurchases => !string.IsNullOrWhiteSpace(PurchasesCheckedForAccount);

    /// <summary>
    /// Best resolved numeric App Store ID across purchases, regional lookup, device metadata,
    /// static catalog, and global lookup.
    /// </summary>
    public long? EffectiveStoreItemId =>
        PurchasedAppStoreId is > 0 ? PurchasedAppStoreId
        : StoreEntry is { AppStoreId: > 0 } ? StoreEntry.AppStoreId
        : DeviceApp.StoreItemId is > 0 ? DeviceApp.StoreItemId
        : KnownCatalogStoreId is > 0 ? KnownCatalogStoreId
        : GlobalLookupStoreId is > 0 ? GlobalLookupStoreId
        : null;
}

/// <summary>
/// Raw device-side scan result before App Store availability lookup.
/// </summary>
public sealed class CloudScanDeviceResult
{
    public required IReadOnlyList<InstalledApp> CloudApps { get; init; }
    public required IReadOnlyList<InstalledApp> AllUserApps { get; init; }
    public string? DetectedOwnerAppleId { get; init; }
}

/// <summary>
/// Full result of scanning a connected device for cloud apps and checking
/// which ones are unavailable in the App Store.
/// </summary>
public sealed class CloudAppScanResult
{
    public required string Udid { get; init; }
    public required IReadOnlyList<CloudAppItem> CloudApps { get; init; }
    public string? DetectedOwnerAppleId { get; init; }
    public bool StoreCheckSucceeded { get; init; }
    public string? PurchasesCheckedForAccount { get; init; }

    public int TotalCloudCount => CloudApps.Count;
    public int UnavailableCount => CloudApps.Count(a => a.IsUnavailableInAppStore);
    public int PurchasedMatchCount => CloudApps.Count(a => a.IsOwnedBySignedInAccount);
}

/// <summary>
/// Live progress reported while scanning a device's purchase history (<c>list-purchases</c>).
/// </summary>
public sealed record PurchaseLoadProgress(
    bool IsAllHistory,
    int? CurrentYear,
    int CompletedYears,
    int TotalYears,
    int LoadedCount,
    TimeSpan Elapsed,
    string Phase = "fetching");

/// <summary>
/// Live progress reported while scanning a connected device for offloaded / cloud apps
/// and verifying their App Store availability.
/// </summary>
public sealed record CloudScanProgress(
    string StageKey,
    int Step,
    int TotalSteps,
    int? CheckedCount = null,
    int? TotalToCheck = null,
    int FoundAppsCount = 0,
    bool IsIndeterminate = false);
