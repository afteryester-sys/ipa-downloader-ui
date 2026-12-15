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

    public bool IsUnavailableInAppStore => Availability == CloudAppAvailability.UnavailableInAppStore;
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

    public int TotalCloudCount => CloudApps.Count;
    public int UnavailableCount => CloudApps.Count(a => a.IsUnavailableInAppStore);
}
